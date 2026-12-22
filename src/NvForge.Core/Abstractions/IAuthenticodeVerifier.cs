namespace NvForge.Core.Abstractions;

/// <summary>
/// Expected X.509 common names for trusted third-party binaries.
/// </summary>
public static class TrustedAuthenticodePublishers
{
    public const string NvidiaCorporation = "NVIDIA Corporation";
    public const string IntelCorporation = "Intel Corporation";
}

/// <summary>
/// Outcome of an Authenticode signature verification check.
/// </summary>
public sealed record AuthenticodeVerificationResult(
    bool IsValid,
    string SignerSubject,
    int NativeStatusCode,
    string FailureReason);

/// <summary>
/// Verifies Windows Authenticode signatures and expected signer identity.
/// </summary>
public interface IAuthenticodeVerifier
{
    AuthenticodeVerificationResult VerifySignature(string filePath, string expectedPublisherName);
}
