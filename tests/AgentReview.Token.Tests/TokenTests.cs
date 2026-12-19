using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace AgentReview.Token.Tests;

[TestClass]
public sealed class TokenTests
{
    [TestMethod]
    public void CreateJwtSignsGitHubAppClaimsWithRs256()
    {
        using var key = RSA.Create(2048);
        const string clientId = "Iv1.test-client";
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        var parts = AppToken.CreateJwt(clientId, key, now).Split('.');

        Assert.HasCount(3, parts);
        Assert.IsTrue(parts.All(part => !part.Contains('=')));
        using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        Assert.AreEqual("RS256", header.RootElement.GetProperty("alg").GetString());
        Assert.AreEqual("JWT", header.RootElement.GetProperty("typ").GetString());
        Assert.AreEqual(clientId, payload.RootElement.GetProperty("iss").GetString());
        Assert.AreEqual(now.ToUnixTimeSeconds() - 60, payload.RootElement.GetProperty("iat").GetInt64());
        Assert.IsInRange(now.ToUnixTimeSeconds() + 1, now.ToUnixTimeSeconds() + 600,
            payload.RootElement.GetProperty("exp").GetInt64());
        Assert.IsTrue(key.VerifyData(
            Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
            Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1));
    }

    [TestMethod]
    [DataRow("protocol=https\nhost=github.com\n\n", true)]
    [DataRow("host=GITHUB.COM\r\npath=333fred/AgentReview.git\r\nprotocol=https\r\n\r\n", true)]
    [DataRow("protocol=http\nhost=github.com\n\n", false)]
    [DataRow("protocol=https\nhost=github.com.example.org\n\n", false)]
    [DataRow("protocol=https\nhost=github.com:443\n\n", false)]
    [DataRow("protocol=https\nhost=example.org\nhost=github.com\n\n", false)]
    [DataRow("protocol=https\n\nhost=github.com\n", false)]
    public void GetOnlyMatchesHttpsGitHub(string request, bool expected)
    {
        using var input = new StringReader(request);
        Assert.AreEqual(expected, CredentialProtocol.ShouldGetToken("get", input));
    }

    [TestMethod]
    [DataRow("store")]
    [DataRow("erase")]
    public void OtherOperationsLeaveInputUnread(string operation)
    {
        using var input = new StringReader("protocol=https\nhost=github.com\n\n");

        Assert.IsFalse(CredentialProtocol.ShouldGetToken(operation, input));
        Assert.AreEqual("protocol=https", input.ReadLine());
    }

    [TestMethod]
    public async Task GhDoesNotStartWhenTokenFails()
    {
        var launched = false;
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await Program.RunAsync(
            ["gh", "pr", "create"],
            TextReader.Null,
            output,
            error,
            () => throw new HelperException("GitHub did not issue an installation token."),
            _ =>
            {
                launched = true;
                return Task.FromResult(0);
            });

        Assert.AreNotEqual(0, exitCode);
        Assert.IsFalse(launched);
        Assert.AreEqual("", output.ToString());
        Assert.AreEqual("GitHub did not issue an installation token.", error.ToString().Trim());
    }

    [TestMethod]
    public async Task GhRunsWithTokenAndRepositoryAndReturnsItsExitCode()
    {
        ProcessStartInfo? started = null;

        var exitCode = await Program.RunAsync(
            ["gh", "pr", "view", "--json", "title"],
            TextReader.Null,
            TextWriter.Null,
            TextWriter.Null,
            () => Task.FromResult(new IssuedToken("ghs_test", "333fred/AgentReview")),
            startInfo =>
            {
                started = startInfo;
                return Task.FromResult(7);
            });

        Assert.AreEqual(7, exitCode);
        Assert.IsNotNull(started);
        Assert.AreEqual("gh", started.FileName);
        CollectionAssert.AreEqual(new[] { "pr", "view", "--json", "title" }, started.ArgumentList.ToArray());
        Assert.AreEqual("ghs_test", started.Environment["GH_TOKEN"]);
        Assert.AreEqual("333fred/AgentReview", started.Environment["GH_REPO"]);
        Assert.AreEqual("github.com", started.Environment["GH_HOST"]);
        Assert.IsFalse(started.Environment.ContainsKey("GH_ENTERPRISE_TOKEN"));
        Assert.IsFalse(started.Environment.ContainsKey("GITHUB_ENTERPRISE_TOKEN"));
    }
}
