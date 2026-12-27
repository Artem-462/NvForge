using NvForge.Core.Abstractions;

namespace NvForge.Tests;

internal sealed class FakeAuthenticodeVerifier(
    string expectedPublisher = TrustedAuthenticodePublishers.NvidiaCorporation,
    bool shouldSucceed = true,
    string failureReason = "Untrusted signature") : IAuthenticodeVerifier
{
    public AuthenticodeVerificationResult VerifySignature(string filePath, string expectedPublisherName)
    {
        if (!shouldSucceed)
        {
            return new AuthenticodeVerificationResult(false, string.Empty, -2146762496, failureReason);
        }

        if (!string.Equals(expectedPublisherName, expectedPublisher, StringComparison.OrdinalIgnoreCase))
        {
            return new AuthenticodeVerificationResult(false, $"CN={expectedPublisher}", 0, "Unexpected publisher.");
        }

        return new AuthenticodeVerificationResult(true, $"CN={expectedPublisher}", 0, string.Empty);
    }
}

internal sealed class CallbackAuthenticodeVerifier(
    Func<string, string, AuthenticodeVerificationResult> handler) : IAuthenticodeVerifier
{
    public AuthenticodeVerificationResult VerifySignature(string filePath, string expectedPublisherName) =>
        handler(filePath, expectedPublisherName);
}
