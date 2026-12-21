using System.Text.Json;
using Gerris.Core.Commands;
using Gerris.Core.Results;

namespace Gerris.Core.Tests.Commands;

/// <summary>G-020: registration, invocation, duplicate rejection and cancellation propagation.</summary>
[TestClass]
public sealed class CommandRegistryTests
{
    private static readonly CommandContext Context = CommandContext.Desktop;

    [TestMethod]
    public async Task InvokeAsync_RegisteredCommand_PassesArgumentsAndReturnsHandlerResult()
    {
        var registry = new CommandRegistry();
        registry.Register(Descriptor("gerris.text.echo"), (ctx, args, _) =>
            ValueTask.FromResult(OperationResult.Success<JsonElement?>(JsonSerializer.SerializeToElement($"{ctx.Origin}:{args!.Value.GetProperty("text").GetString()}", TestJsonStrings.Default.String))));

        var result = await registry.InvokeAsync("gerris.text.echo", JsonDocument.Parse("""{"text":"hi"}""").RootElement, Context, CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("desktop:hi", result.Value!.Value.GetString());
    }

    [TestMethod]
    public async Task Register_DuplicateId_IsRejectedAndOriginalHandlerKept()
    {
        var registry = new CommandRegistry();
        registry.Register(Descriptor("gerris.file.save"), (_, _, _) => Ok("first"));

        var duplicate = registry.Register(Descriptor("gerris.file.save") with { Title = "Other" }, (_, _, _) => Ok("second"));
        var invoked = await registry.InvokeAsync("gerris.file.save", null, Context, CancellationToken.None);

        Assert.IsFalse(duplicate.IsSuccess);
        Assert.AreEqual(ErrorCodes.AlreadyExists, duplicate.Error.Code);
        Assert.AreEqual("first", invoked.Value!.Value.GetString());
        Assert.HasCount(1, registry.List());
        Assert.AreEqual("Save", registry.Find("gerris.file.save")!.Title);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("Gerris.File")]
    [DataRow("gerris file")]
    [DataRow("gerris..save")]
    public void Register_InvalidId_IsRejected(string id)
    {
        var result = new CommandRegistry().Register(Descriptor(id), (_, _, _) => Ok("x"));

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public async Task InvokeAsync_UnknownId_ReturnsNotFound()
    {
        var result = await new CommandRegistry().InvokeAsync("gerris.missing", null, Context, CancellationToken.None);

        Assert.AreEqual(ErrorCodes.NotFound, result.Error!.Code);
    }

    [TestMethod]
    public async Task InvokeAsync_TokenAlreadyCancelled_ThrowsWithoutRunningHandler()
    {
        var registry = new CommandRegistry();
        var ran = false;
        registry.Register(Descriptor("gerris.work"), (_, _, _) =>
        {
            ran = true;
            return Ok("done");
        });

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            await registry.InvokeAsync("gerris.work", null, Context, new CancellationToken(canceled: true)));
        Assert.IsFalse(ran);
    }

    [TestMethod]
    public async Task InvokeAsync_CancelledWhileHandlerRuns_HandlerObservesTokenAndCancellationPropagates()
    {
        var registry = new CommandRegistry();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = false;
        registry.Register(Descriptor("gerris.long"), async (_, _, token) =>
        {
            started.SetResult();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (token.Register(() =>
            {
                observed = true;
                cancelled.SetResult();
            }))
            {
                await cancelled.Task;
            }

            token.ThrowIfCancellationRequested();
            return OperationResult.Success<JsonElement?>(null);
        });
        using var cts = new CancellationTokenSource();

        var invocation = registry.InvokeAsync("gerris.long", null, Context, cts.Token).AsTask();
        await started.Task;
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => invocation);
        Assert.IsTrue(observed);
    }

    [TestMethod]
    public async Task InvokeAsync_HandlerThrows_ReturnsStructuredErrorWithoutStackTrace()
    {
        var registry = new CommandRegistry();
        registry.Register(Descriptor("gerris.broken"), (_, _, _) => throw new InvalidOperationException("boom"));

        var result = await registry.InvokeAsync("gerris.broken", null, Context, CancellationToken.None);

        Assert.AreEqual(ErrorCodes.Internal, result.Error!.Code);
        Assert.AreEqual("InvalidOperationException: boom", result.Error.Message);
    }

    [TestMethod]
    public async Task InvokeAsync_UiOnlyCommandFromNonDesktopOrigin_ReturnsNotFoundWithoutRunning()
    {
        var registry = new CommandRegistry();
        var ran = false;
        registry.Register(Descriptor("gerris.ui.only") with { UiOnly = true }, (_, _, _) =>
        {
            ran = true;
            return Ok("ran");
        });

        var result = await registry.InvokeAsync("gerris.ui.only", null, new CommandContext("mcp", _ => true), CancellationToken.None);

        Assert.AreEqual(ErrorCodes.NotFound, result.Error!.Code);
        Assert.IsFalse(ran);
    }

    [TestMethod]
    public async Task InvokeAsync_RequiredScopeDenied_ReturnsPermissionDeniedWithoutRunning()
    {
        var registry = new CommandRegistry();
        var ran = false;
        registry.Register(Descriptor("gerris.edit") with { RequiredScopes = ["Edit"] }, (_, _, _) =>
        {
            ran = true;
            return Ok("ran");
        });

        var result = await registry.InvokeAsync("gerris.edit", null, new CommandContext("mcp", scope => scope == "Read"), CancellationToken.None);

        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
        Assert.IsFalse(ran);
    }

    [TestMethod]
    public async Task InvokeAsync_RequiredScopeGranted_RunsHandler()
    {
        var registry = new CommandRegistry();
        registry.Register(Descriptor("gerris.edit") with { RequiredScopes = ["Edit"] }, (_, _, _) => Ok("ran"));

        var result = await registry.InvokeAsync("gerris.edit", null, new CommandContext("mcp", scope => scope == "Edit"), CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
    }

    [TestMethod]
    public async Task InvokeAsync_OneOfTwoRequiredScopesMissing_ReturnsPermissionDeniedWithoutRunning()
    {
        var registry = new CommandRegistry();
        var ran = false;
        registry.Register(Descriptor("gerris.start") with { RequiredScopes = ["debug", "execute"] }, (_, _, _) =>
        {
            ran = true;
            return Ok("ran");
        });

        var result = await registry.InvokeAsync("gerris.start", null, new CommandContext("mcp", scope => scope == "debug"), CancellationToken.None);

        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
        Assert.IsFalse(ran);
    }

    [TestMethod]
    public async Task InvokeAsync_ContextWithoutScopePredicate_RunsScopedCommand()
    {
        var registry = new CommandRegistry();
        registry.Register(Descriptor("gerris.edit") with { RequiredScopes = ["Edit"] }, (_, _, _) => Ok("ran"));

        var result = await registry.InvokeAsync("gerris.edit", null, CommandContext.Desktop, CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void Register_NonUiCommandWithoutScope_IsRejectedAsInvalidArgument(string? scope)
    {
        var registry = new CommandRegistry();

        var registered = registry.Register(Descriptor("gerris.file.save") with { RequiredScopes = scope is null ? [] : [scope] }, (_, _, _) => Ok("ran"));

        Assert.AreEqual(ErrorCodes.InvalidArgument, registered.Error?.Code);
        Assert.IsEmpty(registry.List());
    }

    [TestMethod]
    public void Register_UiOnlyCommandWithoutScope_IsAccepted()
    {
        var registry = new CommandRegistry();

        var registered = registry.Register(new CommandDescriptor("gerris.ui.only", "Only", "View", UiOnly: true), (_, _, _) => Ok("ran"));

        Assert.IsTrue(registered.IsSuccess, registered.Error?.ToString());
    }

    private static CommandDescriptor Descriptor(string id) => new(id, "Save", "File", ["Read"]);

    private static ValueTask<OperationResult<JsonElement?>> Ok(string value) =>
        ValueTask.FromResult(OperationResult.Success<JsonElement?>(JsonSerializer.SerializeToElement(value, TestJsonStrings.Default.String)));
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class TestJsonStrings : System.Text.Json.Serialization.JsonSerializerContext;
