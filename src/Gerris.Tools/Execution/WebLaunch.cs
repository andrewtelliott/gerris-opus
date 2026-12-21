using System.Net.Http;
using System.Security.Authentication;
using Gerris.Core.Results;
using Gerris.Platform.Processes;

namespace Gerris.Tools.Execution;

/// <summary>The outcome of one readiness probe of one URL.</summary>
public enum ReadinessState
{
    /// <summary>The server did not answer yet (refused, timed out, or still starting).</summary>
    NotReady,

    /// <summary>The server answered an HTTP request.</summary>
    Ready,

    /// <summary>The server's HTTPS certificate is not trusted by the system. It is never accepted.</summary>
    Untrusted,
}

/// <summary>
/// Waits for a launched web profile's loopback URLs to answer, then opens the browser once. The browser is the platform's
/// own (<see cref="ExternalBrowser"/>); nothing is embedded. Certificates are validated by the system: an untrusted
/// HTTPS certificate is reported as <see cref="CertificateUntrustedCode"/> and no browser is opened.
/// </summary>
public static class WebLaunch
{
    /// <summary>Failure code for an HTTPS readiness probe whose certificate the system does not trust.</summary>
    public const string CertificateUntrustedCode = "certificate_untrusted";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Probes every URL until each answers, then calls <paramref name="openBrowser"/> once with the first URL and returns its
    /// result. The default probe sends an HTTP GET to the URL. Returns a failure, without opening the browser, when the
    /// process ends first, a certificate is untrusted, the timeout passes, or <paramref name="cancellationToken"/> is cancelled.
    /// Only http and https loopback URLs are accepted.
    /// </summary>
    /// <param name="probe">Replaces the HTTP probe; a seam for tests and for other readiness checks.</param>
    public static async Task<OperationResult<Unit>> OpenWhenReadyAsync(
        ExecutionOperation operation,
        IReadOnlyList<Uri> urls,
        Func<Uri, CancellationToken, Task<OperationResult<Unit>>> openBrowser,
        TimeSpan timeout,
        Func<Uri, CancellationToken, Task<ReadinessState>>? probe = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(urls);
        ArgumentNullException.ThrowIfNull(openBrowser);
        if (urls.Count == 0 || urls.Any(url => !IsLoopbackWebUrl(url)))
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, "Readiness is probed only for http or https loopback URLs.");
        }

        using var client = probe is null ? new HttpClient { Timeout = RequestTimeout } : null;
        var probeUrl = probe ?? ((url, token) => ProbeHttpAsync(client!, url, token));
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var token = linked.Token;
        var ready = new bool[urls.Count];
        try
        {
            while (true)
            {
                for (var i = 0; i < urls.Count; i++)
                {
                    if (ready[i])
                    {
                        continue;
                    }

                    var state = await probeUrl(urls[i], token).ConfigureAwait(false);
                    if (state == ReadinessState.Untrusted)
                    {
                        return OperationResult<Unit>.Failure(
                            CertificateUntrustedCode,
                            $"The certificate for {urls[i]} is not trusted by the system; it was not accepted and no browser was opened.");
                    }

                    ready[i] = state == ReadinessState.Ready;
                }

                if (Array.TrueForAll(ready, r => r))
                {
                    break;
                }

                if (operation.Completion.IsCompleted)
                {
                    return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The process exited before its server was ready; no browser was opened.");
                }

                await Task.WhenAny(operation.Completion, Task.Delay(PollInterval, token)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }

            return await openBrowser(urls[0], cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.Timeout, $"The server was not ready within {timeout}; no browser was opened.");
        }
        catch (OperationCanceledException)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.Cancelled, "Waiting for the server was cancelled; no browser was opened.");
        }
    }

    /// <summary>Whether <paramref name="url"/> is an http or https URL whose host is loopback.</summary>
    public static bool IsLoopbackWebUrl(Uri url) => url.Scheme is "http" or "https" && url.IsLoopback;

    /// <summary>
    /// The default probe: any HTTP response means ready. A failed certificate chain is <see cref="ReadinessState.Untrusted"/>;
    /// every other failure is <see cref="ReadinessState.NotReady"/>. Certificate validation is never relaxed.
    /// </summary>
    private static async Task<ReadinessState> ProbeHttpAsync(HttpClient client, Uri url, CancellationToken token)
    {
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            return ReadinessState.Ready;
        }
        catch (HttpRequestException exception)
        {
            return IsCertificateFailure(exception) ? ReadinessState.Untrusted : ReadinessState.NotReady;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ReadinessState.NotReady;
        }
    }

    private static bool IsCertificateFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Opens a URL in the user's default browser through the platform's launcher. http and https only.</summary>
public static class ExternalBrowser
{
    /// <summary>The platform launcher invocation for <paramref name="url"/>: <c>open</c> on macOS and <c>xdg-open</c> on Linux, the URL as one argument.</summary>
    public static OperationResult<ProcessSpec> LaunchSpec(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (url.Scheme is not ("http" or "https"))
        {
            return OperationResult<ProcessSpec>.Failure(ErrorCodes.InvalidArgument, "Only http and https URLs can be opened in the browser.");
        }

        if (OperatingSystem.IsMacOS())
        {
            return OperationResult.Success(new ProcessSpec("open", [url.AbsoluteUri]));
        }

        if (OperatingSystem.IsLinux())
        {
            return OperationResult.Success(new ProcessSpec("xdg-open", [url.AbsoluteUri]));
        }

        return OperationResult<ProcessSpec>.Failure(ErrorCodes.Unsupported, "Opening a browser is not supported on this platform.");
    }

    /// <summary>Runs <see cref="LaunchSpec"/> and succeeds when the platform launcher exits with code 0.</summary>
    public static async Task<OperationResult<Unit>> OpenAsync(Uri url, CancellationToken cancellationToken = default)
    {
        var spec = LaunchSpec(url);
        if (!spec.IsSuccess)
        {
            return OperationResult<Unit>.Failure(spec.Error!);
        }

        var exit = await ProcessRunner.RunAsync(spec.Value, _ => { }, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!exit.IsSuccess)
        {
            return OperationResult<Unit>.Failure(exit.Error!);
        }

        return exit.Value.ExitCode == 0
            ? OperationResult.Success()
            : OperationResult<Unit>.Failure(ErrorCodes.ProviderFailure, $"The platform launcher exited with code {exit.Value.ExitCode}.");
    }
}
