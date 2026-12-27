using System.Security.Cryptography.X509Certificates;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using Xunit;

namespace NvForge.Tests;

public sealed class AuthenticodeVerifierTests : IDisposable
{
    private readonly string _sandboxRoot;

    public AuthenticodeVerifierTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_AuthTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxRoot))
        {
            Directory.Delete(_sandboxRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("CN=NVIDIA Corporation, OU=2-J, O=NVIDIA Corporation, L=Santa Clara, S=California, C=US", "NVIDIA Corporation", true)]
    [InlineData("CN=Intel Corporation, O=Intel Corporation, C=US", "Intel Corporation", true)]
    [InlineData("CN=Evil Corp, OU=NVIDIA Corporation, O=NVIDIA Corporation", "NVIDIA Corporation", false)]
    [InlineData("O=NVIDIA Corporation, C=US", "NVIDIA Corporation", false)]
    [InlineData("CN=NVIDIA Corporation, CN=Evil Corp", "NVIDIA Corporation", false)]
    [InlineData("CN=NVIDIA Corporation Fake, O=Fake", "NVIDIA Corporation", false)]
    public void WindowsAuthenticodeVerifier_MatchesExpectedPublisher_UsesExactCommonName(
        string subject,
        string expectedPublisher,
        bool expectedMatch)
    {
        var dn = new X500DistinguishedName(subject);
        bool matched = WindowsAuthenticodeVerifier.MatchesExpectedPublisher(dn, expectedPublisher, out _);
        Assert.Equal(expectedMatch, matched);
    }

    [Fact]
    public void WindowsAuthenticodeVerifier_UnsignedTempFile_ReturnsInvalid()
    {
        string unsignedFile = Path.Combine(_sandboxRoot, "unsigned.exe");
        File.WriteAllText(unsignedFile, "not a signed PE");

        var verifier = new WindowsAuthenticodeVerifier();
        AuthenticodeVerificationResult result = verifier.VerifySignature(
            unsignedFile,
            TrustedAuthenticodePublishers.NvidiaCorporation);

        Assert.False(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }
}
