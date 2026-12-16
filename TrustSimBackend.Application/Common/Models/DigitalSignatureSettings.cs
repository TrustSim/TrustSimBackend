namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình chứng thư số sàn PAdES PDF và máy chủ đóng dấu thời gian RFC 3161 TSA.
/// </summary>
public class DigitalSignatureSettings
{
    public const string SectionName = "DigitalSignature";

    public string CertPath { get; set; } = "keys/trustsim-platform.pfx";
    public string CertPassword { get; set; } = string.Empty;
    public string TsaUrl { get; set; } = "https://tsa.vnpt.vn";
}
