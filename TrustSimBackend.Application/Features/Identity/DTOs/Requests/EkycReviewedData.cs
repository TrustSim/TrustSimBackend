using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Domain.Entities.Identity;

namespace TrustSimBackend.Application.Features.Identity.DTOs.Requests;

/// <summary>User assertions checked against stored OCR for automatic approval or reviewed manually.</summary>
public record EkycReviewedData(string FullName, string IdentityNumber, string DateOfBirth, string Address)
{
    public EkycReviewedData NormalizeAndValidate()
    {
        static string Clean(string? value) => Regex.Replace((value ?? "").Normalize(NormalizationForm.FormC).Trim(), @"\s+", " ");
        var name = Clean(FullName);
        var identity = (IdentityNumber ?? "").Trim();
        var address = Clean(Address);
        if (name.Length is < 2 or > 150 || name.Any(char.IsControl))
            throw new BadRequestException("Họ tên phải có từ 2 đến 150 ký tự.");
        if (!Regex.IsMatch(identity, @"^[0-9]{12}$"))
            throw new BadRequestException("Số căn cước phải gồm đúng 12 chữ số.");
        if (!global::System.DateTime.TryParseExact(DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob.Date > global::System.DateTime.UtcNow.Date || dob.Year < 1900)
            throw new BadRequestException("Ngày sinh không hợp lệ. Vui lòng nhập theo yyyy-MM-dd.");
        if (address.Length is < 3 or > 200 || address.Any(char.IsControl))
            throw new BadRequestException("Địa chỉ trên giấy tờ phải có từ 3 đến 200 ký tự.");
        return new(name, identity, dob.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), address);
    }

    public void ApplyTo(UserProfile profile)
    {
        var data = NormalizeAndValidate();
        profile.FullName = data.FullName;
        profile.IdentityNumber = data.IdentityNumber;
        profile.DateOfBirth = global::System.DateTime.SpecifyKind(global::System.DateTime.ParseExact(data.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture), DateTimeKind.Utc);
        profile.Address = data.Address;
    }

    public static EkycReviewedData? Read(string? json) => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<EkycReviewedData>(json);
}
