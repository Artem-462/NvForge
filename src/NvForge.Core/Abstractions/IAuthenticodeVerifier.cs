namespace NvForge.Core.Abstractions;

public static class TrustedAuthenticodePublishers
{
    public const string NvidiaCorporation = "NVIDIA Corporation";
    public const string IntelCorporation = "Intel Corporation";
}

public sealed record AuthenticodeVerificationResult(
    bool IsValid,
    string SignerSubject,
    int NativeStatusCode,
    string FailureReason);

public interface IAuthenticodeVerifier
{
    AuthenticodeVerificationResult VerifySignature(string filePath, string expectedPublisherName);
}
