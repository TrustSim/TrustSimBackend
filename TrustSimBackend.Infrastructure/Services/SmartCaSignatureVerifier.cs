using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Xác minh mật mã chữ ký số VNPT SmartCA đối chiếu với đúng mã băm SHA-256 tài liệu và chứng thư số X.509 đã chọn.
/// Hỗ trợ cả chữ ký hash thô (RSA PKCS#1 v1.5 / PSS, ECDSA IEEE/DER) và bao thư CMS/PKCS#7 SignedData.
/// </summary>
public class SmartCaSignatureVerifier : ISmartCaSignatureVerifier
{
    public SmartCaSignatureVerificationResult Verify(
        string signatureValueBase64,
        string expectedDataToBeSignedHex,
        string certificateDataBase64,
        string expectedSerialNumber,
        DateTime verificationTimeUtc)
    {
        if (string.IsNullOrWhiteSpace(signatureValueBase64))
        {
            return new SmartCaSignatureVerificationResult(false, "Thiếu giá trị chữ ký số trả về từ VNPT SmartCA.");
        }

        if (string.IsNullOrWhiteSpace(expectedDataToBeSignedHex))
        {
            return new SmartCaSignatureVerificationResult(false, "Thiếu mã băm SHA-256 tài liệu gốc để đối chiếu.");
        }

        byte[] expectedHashBytes;
        try
        {
            expectedHashBytes = Convert.FromHexString(expectedDataToBeSignedHex.Trim());
        }
        catch (FormatException)
        {
            return new SmartCaSignatureVerificationResult(false, "Mã băm tài liệu gốc không phải chuỗi Hex hợp lệ.");
        }

        if (expectedHashBytes.Length != 32)
        {
            return new SmartCaSignatureVerificationResult(false, "Mã băm tài liệu gốc phải là SHA-256 (32 bytes).");
        }

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(CleanBase64(signatureValueBase64));
        }
        catch (FormatException)
        {
            return new SmartCaSignatureVerificationResult(false, "Giá trị chữ ký số không phải chuỗi Base64 hợp lệ.");
        }

        if (signatureBytes.Length == 0)
        {
            return new SmartCaSignatureVerificationResult(false, "Dữ liệu chữ ký số rỗng.");
        }

        X509Certificate2 cert;
        try
        {
            cert = ParseCertificate(certificateDataBase64);
        }
        catch (Exception)
        {
            return new SmartCaSignatureVerificationResult(false, "Chứng thư số X.509 của người ký không hợp lệ hoặc không thể giải mã.");
        }

        using (cert)
        {
            if (!string.IsNullOrWhiteSpace(expectedSerialNumber))
            {
                var certSerialNorm = NormalizeSerial(cert.SerialNumber);
                var expectedSerialNorm = NormalizeSerial(expectedSerialNumber);
                if (!string.Equals(certSerialNorm, expectedSerialNorm, StringComparison.OrdinalIgnoreCase))
                {
                    return new SmartCaSignatureVerificationResult(
                        false,
                        $"Số serial chứng thư số không khớp (kỳ vọng '{expectedSerialNumber}', thực tế '{cert.SerialNumber}').");
                }
            }

            var verifyUtc = verificationTimeUtc.Kind == DateTimeKind.Utc
                ? verificationTimeUtc
                : verificationTimeUtc.ToUniversalTime();

            if (verifyUtc < cert.NotBefore.ToUniversalTime() || verifyUtc > cert.NotAfter.ToUniversalTime())
            {
                return new SmartCaSignatureVerificationResult(
                    false,
                    "Chứng thư số SmartCA đã hết hạn hoặc chưa đến thời điểm có hiệu lực.");
            }

            // 1. Thử xác minh theo chữ ký hash thô bằng khóa công khai RSA (chuẩn phổ biến cho sign_type="hash")
            using (var rsa = cert.GetRSAPublicKey())
            {
                if (rsa != null)
                {
                    if (rsa.VerifyHash(expectedHashBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    {
                        return new SmartCaSignatureVerificationResult(true, null, "RSA-SHA256-PKCS1", cert.Thumbprint);
                    }

                    if (rsa.VerifyHash(expectedHashBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                    {
                        return new SmartCaSignatureVerificationResult(true, null, "RSA-SHA256-PSS", cert.Thumbprint);
                    }
                }
            }

            // 2. Thử xác minh theo chữ ký hash thô bằng khóa công khai ECDSA
            using (var ecdsa = cert.GetECDsaPublicKey())
            {
                if (ecdsa != null)
                {
                    if (ecdsa.VerifyHash(expectedHashBytes, signatureBytes, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                    {
                        return new SmartCaSignatureVerificationResult(true, null, "ECDSA-SHA256-IEEE", cert.Thumbprint);
                    }

                    if (ecdsa.VerifyHash(expectedHashBytes, signatureBytes, DSASignatureFormat.Rfc3279DerSequence))
                    {
                        return new SmartCaSignatureVerificationResult(true, null, "ECDSA-SHA256-DER", cert.Thumbprint);
                    }
                }
            }

            // 3. Thử xác minh theo định dạng bao thư CMS / PKCS#7 SignedData
            if (TryVerifyCmsSignedData(signatureBytes, expectedHashBytes, cert, out var cmsAlgorithm))
            {
                return new SmartCaSignatureVerificationResult(true, null, cmsAlgorithm, cert.Thumbprint);
            }

            return new SmartCaSignatureVerificationResult(
                false,
                "Chữ ký số không khớp với mã băm tài liệu gốc hoặc chứng thư số đã chọn.");
        }
    }

    private static bool TryVerifyCmsSignedData(
        byte[] signatureBytes,
        byte[] expectedHashBytes,
        X509Certificate2 expectedCert,
        out string? algorithm)
    {
        algorithm = null;
        try
        {
            var bcCert = new X509CertificateParser().ReadCertificate(expectedCert.RawData);
            if (bcCert == null)
            {
                return false;
            }

            // Hỗ trợ cả CMS detached (nội dung là hash) và CMS attached
            CmsSignedData cms;
            try
            {
                cms = new CmsSignedData(new CmsProcessableByteArray(expectedHashBytes), signatureBytes);
            }
            catch
            {
                cms = new CmsSignedData(signatureBytes);
            }

            var signerInfos = cms.GetSignerInfos().GetSigners();
            foreach (SignerInformation signer in signerInfos)
            {
                if (!signer.Verify(bcCert))
                {
                    continue;
                }

                // Kiểm tra MessageDigest trong SignedAttributes phải khớp đúng SHA-256 của tài liệu gốc
                var signedAttrs = signer.SignedAttributes;
                if (signedAttrs != null)
                {
                    var digestAttr = signedAttrs[PkcsObjectIdentifiers.Pkcs9AtMessageDigest];
                    if (digestAttr?.AttrValues.Count > 0 &&
                        digestAttr.AttrValues[0] is Asn1OctetString octet)
                    {
                        var signedDigest = octet.GetOctets();
                        if (CryptographicOperations.FixedTimeEquals(signedDigest, expectedHashBytes))
                        {
                            algorithm = "CMS-PKCS7-SHA256";
                            return true;
                        }

                        // Trường hợp CMS ký trên mảng bytes của chính hash (digest = SHA256(expectedHashBytes))
                        var hashOfHash = SHA256.HashData(expectedHashBytes);
                        if (CryptographicOperations.FixedTimeEquals(signedDigest, hashOfHash))
                        {
                            algorithm = "CMS-PKCS7-DETACHED-HASH";
                            return true;
                        }

                        continue;
                    }
                }

                // Nếu CMS không có SignedAttributes nhưng có contentDigest khớp
                var computedDigest = signer.GetContentDigest();
                if (computedDigest != null &&
                    (CryptographicOperations.FixedTimeEquals(computedDigest, expectedHashBytes) ||
                     CryptographicOperations.FixedTimeEquals(computedDigest, SHA256.HashData(expectedHashBytes))))
                {
                    algorithm = "CMS-PKCS7";
                    return true;
                }
            }
        }
        catch
        {
            // Không phải gói CMS/PKCS#7 hợp lệ
        }

        return false;
    }

    private static X509Certificate2 ParseCertificate(string certificateDataBase64)
    {
        if (string.IsNullOrWhiteSpace(certificateDataBase64))
        {
            throw new ArgumentException("Empty certificate data.");
        }

        var trimmed = certificateDataBase64.Trim();
        if (trimmed.Contains("BEGIN CERTIFICATE", StringComparison.OrdinalIgnoreCase))
        {
            return X509Certificate2.CreateFromPem(trimmed);
        }

        var certBytes = Convert.FromBase64String(CleanBase64(trimmed));
        return new X509Certificate2(certBytes);
    }

    private static string CleanBase64(string input)
    {
        return input
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    private static string NormalizeSerial(string serial)
    {
        var cleaned = serial
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim()
            .TrimStart('0');

        return cleaned.Length == 0 ? "0" : cleaned.ToUpperInvariant();
    }
}
