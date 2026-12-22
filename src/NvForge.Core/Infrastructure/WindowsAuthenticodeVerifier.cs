using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Verifies PE Authenticode signatures via wintrust.dll WinVerifyTrust and checks exact signer CN.
/// </summary>
public sealed class WindowsAuthenticodeVerifier : IAuthenticodeVerifier
{
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdUiContextExecute = 0;
    private const string CommonNameOid = "2.5.4.3";

    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public AuthenticodeVerificationResult VerifySignature(string filePath, string expectedPublisherName)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new AuthenticodeVerificationResult(false, string.Empty, -1, "Target file does not exist.");
        }

        if (string.IsNullOrWhiteSpace(expectedPublisherName))
        {
            return new AuthenticodeVerificationResult(false, string.Empty, -1, "Expected publisher name is empty.");
        }

        nint filePathPtr = nint.Zero;
        nint fileInfoPtr = nint.Zero;
        WINTRUST_DATA trustData = default;
        Guid actionGuid = WinTrustActionGenericVerifyV2;
        bool stateOpened = false;

        try
        {
            filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePathPtr,
                hFile = nint.Zero,
                pgKnownSubject = nint.Zero
            };

            fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

            trustData = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                pPolicyCallbackData = nint.Zero,
                pSIPClientData = nint.Zero,
                dwUIChoice = WtdUiNone,
                // Skip network revocation checks so verification works offline and in Safe Mode
                // while still validating the PE hash, trusted root chain, and disallowed stores.
                fdwRevocationChecks = WtdRevokeNone,
                dwUnionChoice = WtdChoiceFile,
                pInfoStruct = fileInfoPtr,
                dwStateAction = WtdStateActionVerify,
                hWVTStateData = nint.Zero,
                pwszURLReference = nint.Zero,
                dwProvFlags = 0,
                dwUIContext = WtdUiContextExecute,
                pSignatureSettings = nint.Zero
            };

            stateOpened = true;
            int status = WinVerifyTrust(new nint(-1), ref actionGuid, ref trustData);
            if (status != 0)
            {
                return new AuthenticodeVerificationResult(
                    false,
                    string.Empty,
                    status,
                    $"WinVerifyTrust failed with status 0x{unchecked((uint)status):X8}.");
            }

            string signerSubject;
            using (X509Certificate baseCert = X509Certificate.CreateFromSignedFile(filePath))
            using (var cert = new X509Certificate2(baseCert))
            {
                signerSubject = cert.Subject;
                string simpleName = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false)?.Trim() ?? string.Empty;
                if (!string.Equals(simpleName, expectedPublisherName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    !MatchesExpectedPublisher(cert.SubjectName, expectedPublisherName, out string commonName))
                {
                    string reportedName = !string.IsNullOrEmpty(simpleName) ? simpleName : signerSubject;
                    return new AuthenticodeVerificationResult(
                        false,
                        signerSubject,
                        status,
                        $"Unexpected signer CN '{reportedName}' (expected '{expectedPublisherName}').");
                }

                if (!string.Equals(commonName, expectedPublisherName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return new AuthenticodeVerificationResult(
                        false,
                        signerSubject,
                        status,
                        $"Unexpected signer CN '{commonName}' (expected '{expectedPublisherName}').");
                }
            }

            return new AuthenticodeVerificationResult(true, signerSubject, 0, string.Empty);
        }
        catch (Exception ex)
        {
            return new AuthenticodeVerificationResult(false, string.Empty, -1, ex.Message);
        }
        finally
        {
            if (stateOpened && trustData.hWVTStateData != nint.Zero)
            {
                try
                {
                    trustData.dwStateAction = WtdStateActionClose;
                    _ = WinVerifyTrust(new nint(-1), ref actionGuid, ref trustData);
                }
                catch
                {
                    // Ignore cleanup failure for state handle.
                }
            }

            if (fileInfoPtr != nint.Zero)
            {
                Marshal.FreeHGlobal(fileInfoPtr);
            }

            if (filePathPtr != nint.Zero)
            {
                Marshal.FreeCoTaskMem(filePathPtr);
            }
        }
    }

    /// <summary>
    /// Compares the certificate subject's CN RDN exactly against the expected publisher name.
    /// </summary>
    public static bool MatchesExpectedPublisher(
        X500DistinguishedName subjectName,
        string expectedPublisherName,
        out string commonName)
    {
        commonName = string.Empty;
        if (subjectName is null || string.IsNullOrWhiteSpace(expectedPublisherName))
        {
            return false;
        }

        try
        {
            string? foundCommonName = null;
            int cnCount = 0;

            foreach (X500RelativeDistinguishedName rdn in subjectName.EnumerateRelativeDistinguishedNames())
            {
                if (rdn.HasMultipleElements)
                {
                    continue;
                }

                if (string.Equals(rdn.GetSingleElementType().Value, CommonNameOid, StringComparison.Ordinal))
                {
                    cnCount++;
                    foundCommonName = rdn.GetSingleElementValue()?.Trim() ?? string.Empty;
                }
            }

            if (cnCount != 1 || string.IsNullOrEmpty(foundCommonName))
            {
                commonName = foundCommonName ?? string.Empty;
                return false;
            }

            commonName = foundCommonName;
            return string.Equals(foundCommonName, expectedPublisherName.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(nint hWnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public nint pcwszFilePath;
        public nint hFile;
        public nint pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public nint pPolicyCallbackData;
        public nint pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public nint pInfoStruct;
        public uint dwStateAction;
        public nint hWVTStateData;
        public nint pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public nint pSignatureSettings;
    }
}
