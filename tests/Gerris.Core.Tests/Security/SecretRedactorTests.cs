using Gerris.Core.Results;
using Gerris.Core.Security;

namespace Gerris.Core.Tests.Security;

/// <summary>G-290: secret values removed from diagnostics, logs and errors, including escaped forms.</summary>
[TestClass]
public sealed class SecretRedactorTests
{
    private const string Token = "ghp_0123456789abcdef";

    [TestMethod]
    public void Redact_RegisteredSecret_IsReplaced()
    {
        var redactor = new SecretRedactor([Token]);

        Assert.AreEqual($"auth with {SecretRedactor.Marker} failed", redactor.Redact($"auth with {Token} failed"));
    }

    [TestMethod]
    public void Redact_ShortSecret_IsNotRedacted()
    {
        var redactor = new SecretRedactor(["abc"]);

        Assert.AreEqual("abc and abcdef", redactor.Redact("abc and abcdef"));
    }

    [TestMethod]
    public void Redact_EnvironmentVariableWithSecretName_IsRedactedButOtherValuesAreNot()
    {
        var environment = new KeyValuePair<string, string?>[]
        {
            new("GITHUB_TOKEN", Token),
            new("db_password", "correct-horse-battery"),
            new("HOME", "/Users/someone"),
            new("EMPTY_SECRET", null),
        };
        var redactor = new SecretRedactor([], environment);

        Assert.AreEqual(
            $"{SecretRedactor.Marker} {SecretRedactor.Marker} /Users/someone",
            redactor.Redact($"{Token} correct-horse-battery /Users/someone"));
    }

    [TestMethod]
    public void Redact_UrlEscapedAndJsonEscapedForms_AreReplaced()
    {
        const string secret = "p@ss word\"1\\x";
        var redactor = new SecretRedactor([secret]);
        var url = "https://host/?key=" + Uri.EscapeDataString(secret);
        var json = "{\"value\":\"p@ss word\\\"1\\\\x\"}";

        var redacted = redactor.Redact($"{url} {json}");

        Assert.AreEqual($"https://host/?key={SecretRedactor.Marker} {{\"value\":\"{SecretRedactor.Marker}\"}}", redacted);
    }

    [TestMethod]
    public void Redact_OverlappingSecrets_LongestMatchWins()
    {
        var redactor = new SecretRedactor(["abcdefgh", "abcdefghijkl"]);

        Assert.AreEqual($"[{SecretRedactor.Marker}] and {SecretRedactor.Marker}", redactor.Redact("[abcdefghijkl] and abcdefghijkl"));
        Assert.AreEqual($"{SecretRedactor.Marker}ij", redactor.Redact("abcdefghij"));
    }

    [TestMethod]
    public void Redact_NullOrNoSecrets_ReturnsInputUnchanged()
    {
        var redactor = new SecretRedactor([]);

        Assert.IsNull(redactor.Redact((string?)null));
        Assert.AreEqual("nothing to hide", redactor.Redact("nothing to hide"));
    }

    [TestMethod]
    public void Redact_OperationErrorWithDetails_RedactsMessageDetailKeysAndValues()
    {
        var redactor = new SecretRedactor([Token]);
        var error = new OperationError(
            ErrorCodes.ProviderFailure,
            $"request with {Token} rejected",
            new Dictionary<string, string> { ["url"] = $"https://x/?t={Token}", [Token] = "value" });

        var redacted = redactor.Redact(error);

        Assert.AreEqual(ErrorCodes.ProviderFailure, redacted.Code);
        Assert.AreEqual($"request with {SecretRedactor.Marker} rejected", redacted.Message);
        Assert.AreEqual($"https://x/?t={SecretRedactor.Marker}", redacted.Details!["url"]);
        Assert.AreEqual("value", redacted.Details[SecretRedactor.Marker]);
        Assert.IsFalse(redacted.Details.ContainsKey(Token));
    }

    [TestMethod]
    public void FromException_MultiLineSecret_LeaksNoFragmentOfFirstLine()
    {
        const string pem = "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASC\n-----END PRIVATE KEY-----";
        var redactor = new SecretRedactor([pem]);

        var error = redactor.FromException(new InvalidOperationException($"key load failed: {pem}"));

        Assert.AreEqual($"InvalidOperationException: key load failed: {SecretRedactor.Marker}", error.Message);
        Assert.IsFalse(error.Message.Contains("PRIVATE KEY", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("GITHUB_TOKEN")]
    [DataRow("db_password")]
    [DataRow("ConnectionString")]
    [DataRow("CONNECTION_STRING")]
    [DataRow("MY_PRIVATE_KEY")]
    public void IsSecretName_SecretLikeName_IsTrue(string name)
    {
        Assert.IsTrue(SecretRedactor.IsSecretName(name));
    }

    [TestMethod]
    [DataRow("HOME")]
    [DataRow("PATH")]
    [DataRow("EDITOR")]
    public void IsSecretName_OrdinaryName_IsFalse(string name)
    {
        Assert.IsFalse(SecretRedactor.IsSecretName(name));
    }

    [TestMethod]
    public void FromException_MessageContainingSecret_IsRedacted()
    {
        var redactor = new SecretRedactor([Token]);

        var error = redactor.FromException(new InvalidOperationException($"server refused {Token}\nstack detail"));

        Assert.AreEqual(ErrorCodes.Internal, error.Code);
        Assert.AreEqual($"InvalidOperationException: server refused {SecretRedactor.Marker}", error.Message);
    }
}
