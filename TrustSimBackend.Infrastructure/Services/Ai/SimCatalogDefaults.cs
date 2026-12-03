using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Infrastructure.Services.Ai;

/// <summary>
/// Danh mục Master Catalog mặc định dùng chung cho <c>DbSeeder</c> và dự phòng khi cơ sở dữ liệu
/// trong môi trường Unit Test Offline chưa được seed.
/// </summary>
internal static class SimCatalogDefaults
{
    private const string AscendingSequencesRegex =
        @"^(?:012|123|234|345|456|567|678|789|0123|1234|2345|3456|4567|5678|6789|01234|12345|23456|34567|45678|56789|012345|123456|234567|345678|456789|0123456|1234567|2345678|3456789|01234567|12345678|23456789)$";

    private const string DescendingSequencesRegex =
        @"^(?:987|876|765|654|543|432|321|210|9876|8765|7654|6543|5432|4321|3210|98765|87654|76543|65432|54321|43210|987654|876543|765432|654321|543210|9876543|8765432|7654321|6543210|98765432|87654321|76543210)$";

    public static List<FormatRhythm> BuildDefaultFormatRhythms() => new()
    {
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000001"), FormatRhythmName = "Nhịp đều 5 cặp (Đại Taxi / Lặp 5)", Value = "2.2.2.2.2", BasePriceFactor = 1.30f, Description = "Ngắt 5 block 2 số (09.xx.xx.xx.xx) làm nổi bật 4 cặp thế số hoặc lặp đôi liên tiếp. VD: 09.86.86.86.86" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000002"), FormatRhythmName = "Nhịp cụm đôi 4-4 (Đôi Bát Tứ)", Value = "2.4.4", BasePriceFactor = 1.25f, Description = "Ngắt 09.xxxx.xxxx làm nổi bật 2 cụm tứ quý hoặc 2 cụm 4 số có nghĩa. VD: 09.6666.8888, 09.6868.3979" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000003"), FormatRhythmName = "Nhịp Bát quý / Sảnh dài", Value = "2.8", BasePriceFactor = 1.35f, Description = "Ngắt 09.xxxxxxxx phô diễn toàn bộ 8 số VIP liên tiếp phía sau. VD: 09.88888888, 09.12345678" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000004"), FormatRhythmName = "Nhịp Lục quý đuôi", Value = "4.6", BasePriceFactor = 1.25f, Description = "Ngắt 09xx.xxxxxx làm nổi bật trọn vẹn cụm lục quý hoặc sảnh 6 số đuôi. VD: 0909.999999" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000005"), FormatRhythmName = "Nhịp Tam hoa kép", Value = "4.3.3", BasePriceFactor = 1.20f, Description = "Ngắt 09xx.xxx.xxx làm nổi bật 2 bộ tam hoa hoặc 2 cụm 3 số liên tiếp. VD: 0988.666.888" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000006"), FormatRhythmName = "Nhịp 3 cặp + Tứ quý đuôi", Value = "2.2.2.4", BasePriceFactor = 1.20f, Description = "Ngắt 09.xx.xx.xxxx làm nổi bật 2 cặp giữa và cụm 4 số đuôi. VD: 09.68.79.8888" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000007"), FormatRhythmName = "Nhịp kẹp Tứ quý giữa", Value = "3.4.3", BasePriceFactor = 1.15f, Description = "Ngắt 09x.xxxx.xxx làm nổi bật cụm 4 số ở giữa và cụm 3 số đuôi. VD: 091.8888.999" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000008"), FormatRhythmName = "Nhịp Gánh đôi cân xứng", Value = "3.2.2.3", BasePriceFactor = 1.10f, Description = "Ngắt 09x.xx.xx.xxx cấu trúc gánh đối xứng hoặc cặp đôi giữa. VD: 098.68.79.890" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000009"), FormatRhythmName = "Nhịp Song long / Cân bằng", Value = "5.5", BasePriceFactor = 1.15f, Description = "Ngắt 09xxx.xxxxx chia đều 2 nửa 5 số cân bằng. VD: 09168.09168" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000010"), FormatRhythmName = "Nhịp chuẩn viễn thông", Value = "3.3.4", BasePriceFactor = 1.00f, Description = "Định dạng ngắt mặc định tiêu chuẩn 09x.xxx.xxxx" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000011"), FormatRhythmName = "Nhịp Phổ thông", Value = "NORMAL", BasePriceFactor = 1.00f, Description = "Số thông thường không thuộc các thế nhịp đặc thù" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000012"), FormatRhythmName = "Nhịp Ngũ quý đuôi", Value = "3.2.5", BasePriceFactor = 1.22f, Description = "Ngắt 09x.xx.xxxxx tôn vinh trọn vẹn cụm Ngũ quý hoặc Sảnh 5 ở đuôi. VD: 098.56.88888" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000013"), FormatRhythmName = "Nhịp Đôi Tứ - Cặp Đuôi", Value = "4.4.2", BasePriceFactor = 1.18f, Description = "Ngắt xxxx.yyyy.zz tách hai cụm 4 số kết hợp cặp 2 số đuôi có nghĩa. VD: 0968.3979.88" },
        new() { Id = Guid.Parse("f1000000-0000-0000-0000-000000000014"), FormatRhythmName = "Nhịp Tam hoa thân - Cặp đôi đuôi", Value = "3.3.2.2", BasePriceFactor = 1.15f, Description = "Ngắt 09x.xxx.xx.xx kết hợp cụm 3 số thân với 2 cặp tài lộc đuôi. VD: 098.666.68.79" }
    };

    public static List<SimCategory> BuildDefaultSimCategories() => new()
    {
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000001"), CategoryCode = "BAT_QUY", CategoryName = "SIM Bát quý", Description = "Đẳng cấp siêu VIP 8 số trùng lặp", ValuationMultiplier = 20.0f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(\d)\1{7}$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000002"), CategoryCode = "LUC_QUY", CategoryName = "SIM Lục quý", Description = "6 chữ số giống nhau liên tiếp", ValuationMultiplier = 12.0f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(\d)\1{5}$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000003"), CategoryCode = "NGU_QUY", CategoryName = "SIM Ngũ quý", Description = "5 chữ số giống nhau liên tiếp", ValuationMultiplier = 7.0f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(\d)\1{4}$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000004"), CategoryCode = "TU_QUY", CategoryName = "SIM Tứ quý", Description = "4 chữ số giống nhau trong cụm", ValuationMultiplier = 4.0f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(\d)\1{3}$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000005"), CategoryCode = "SANH_TIEN", CategoryName = "SIM Sảnh tiến", Description = "Chuỗi số tiến đều mang ý nghĩa thăng tiến", ValuationMultiplier = 3.0f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = AscendingSequencesRegex },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000006"), CategoryCode = "THAN_TAI", CategoryName = "SIM Thần tài", Description = "Cụm đuôi kết thúc bằng 79 hoặc 39 mang lại may mắn", ValuationMultiplier = 1.55f, MatchScope = SimCategoryMatchScope.TAIL_BLOCK, PatternRegex = @"^(?!3979$|7939$|7979$|3939$)\d{1,2}(?:39|79)$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000007"), CategoryCode = "LOC_PHAT", CategoryName = "SIM Lộc phát", Description = "Cụm đuôi kết thúc bằng 68 hoặc 86 phát tài phát lộc", ValuationMultiplier = 1.55f, MatchScope = SimCategoryMatchScope.TAIL_BLOCK, PatternRegex = @"^(?!6868$|8686$|1368$)\d{1,2}(?:68|86)$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000008"), CategoryCode = "LAP_DOI", CategoryName = "SIM Lặp đôi", Description = "Cặp hoặc cụm số lặp lại nhịp nhàng", ValuationMultiplier = 2.0f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(?!(\d)\1+$)(\d{2,5})\2+$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000009"), CategoryCode = "PHONG_THUY", CategoryName = "SIM Phong thủy", Description = "Chứa mật độ cao chữ số vượng khí 6, 8, 9", ValuationMultiplier = 1.8f, MatchScope = SimCategoryMatchScope.FULL_NUMBER, PatternRegex = @"^(?=(?:.*[689]){6,})\d{10}$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000010"), CategoryCode = "SIM_THUONG", CategoryName = "SIM Phổ thông", Description = "Số điện thoại thông thường", ValuationMultiplier = 1.0f, MatchScope = SimCategoryMatchScope.FALLBACK_DEFAULT, PatternRegex = null },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000011"), CategoryCode = "LOC_PHAT_KEP", CategoryName = "SIM Lộc phát kép (6868)", Description = "Đại lộc phát tài, nhân đôi vượng khí thương trường", ValuationMultiplier = 3.5f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(?:6868|8686)$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000012"), CategoryCode = "CAT_TUONG_1368", CategoryName = "SIM Sinh tài lộc phát (1368)", Description = "Cát tường đỉnh cao: Sinh tài lộc phát trọn vẹn bốn mùa", ValuationMultiplier = 3.5f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^1368$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000013"), CategoryCode = "THAN_TAI_KEP", CategoryName = "SIM Thần tài kép (3979)", Description = "Thần tài lớn nhỏ tương hỗ, công danh rực rỡ", ValuationMultiplier = 3.0f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(?:3979|7939|7979|3939)$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000014"), CategoryCode = "THAN_TAI_LON", CategoryName = "SIM Thần tài lớn (79)", Description = "Cụm 79 phù trợ kinh doanh buôn bán đại thắng", ValuationMultiplier = 2.2f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^79$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000015"), CategoryCode = "THAN_TAI_NHO", CategoryName = "SIM Thần tài nhỏ (39)", Description = "Cụm 39 hanh thông may mắn tài lộc", ValuationMultiplier = 1.8f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^39$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000016"), CategoryCode = "ONG_DIA_KEP", CategoryName = "SIM Ông Địa kép (3878)", Description = "Vượng khí đất đai, đắc lợi cho giới bất động sản", ValuationMultiplier = 2.2f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(?:3878|7838|3838|7878)$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000017"), CategoryCode = "ONG_DIA", CategoryName = "SIM Ông Địa (38/78)", Description = "Cụm 38 hoặc 78 bảo hộ gia đạo và điền trạch", ValuationMultiplier = 1.6f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(?:38|78)$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000018"), CategoryCode = "SIM_NAM_SINH", CategoryName = "SIM Năm sinh", Description = "Dãy số mang mốc năm sinh thể hiện bản sắc cá nhân", ValuationMultiplier = 1.7f, MatchScope = SimCategoryMatchScope.TAIL_BLOCK, PatternRegex = @"^(?:19[5-9]\d|20[0-2]\d|2030)$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000019"), CategoryCode = "KHONG_THAT_BAT", CategoryName = "SIM Không 4-7 (Sạch số)", Description = "Số sạch hoàn toàn không dính 4 và 7, vượng khí thuần khiết", ValuationMultiplier = 1.35f, MatchScope = SimCategoryMatchScope.FULL_NUMBER, PatternRegex = @"^[^47]{10}$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000020"), CategoryCode = "TAM_HOA", CategoryName = "SIM Tam hoa", Description = "Bộ ba số giống nhau vững chãi như kiềng ba chân", ValuationMultiplier = 1.8f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(\d)\1{2}$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000021"), CategoryCode = "GANH_DAO", CategoryName = "SIM Gánh đảo", Description = "Cấu trúc gánh đối xứng cân bằng âm dương", ValuationMultiplier = 1.4f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^(?!(\d)\1{2,})(?:(\d)\d\2|(\d)(\d)\4\3|(\d)(\d)\d\6\5|(\d)\7)$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000022"), CategoryCode = "DAI_TAXI_86", CategoryName = "SIM Đại Taxi Lộc Phát (86)", Description = "Cực phẩm 4 cặp 86 liên tiếp, đại phú đại quý tột đỉnh", ValuationMultiplier = 10.0f, MatchScope = SimCategoryMatchScope.FORMATTED_CADENCE, PatternRegex = @"^\d{2}\.86\.86\.86\.86$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000023"), CategoryCode = "DAI_TAXI_68", CategoryName = "SIM Đại Taxi Phát Lộc (68)", Description = "Cực phẩm 4 cặp 68 liên tiếp, vượng khí kinh doanh ngút trời", ValuationMultiplier = 9.0f, MatchScope = SimCategoryMatchScope.FORMATTED_CADENCE, PatternRegex = @"^\d{2}\.68\.68\.68\.68$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000024"), CategoryCode = "LOC_PHAT_86", CategoryName = "SIM Phát Lộc (86)", Description = "Cặp số 86 tượng trưng cho sự phát triển tài lộc", ValuationMultiplier = 2.2f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^86$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000025"), CategoryCode = "LOC_PHAT_68", CategoryName = "SIM Lộc Phát (68)", Description = "Cặp số 68 tượng trưng cho lộc tài hưng vượng", ValuationMultiplier = 2.0f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = @"^68$" },
        new() { Id = Guid.Parse("ca000000-0000-0000-0000-000000000026"), CategoryCode = "SANH_LUI", CategoryName = "SIM Sảnh lùi", Description = "Chuỗi chữ số giảm đều uy quyền, tiền hung hậu cát", ValuationMultiplier = 2.4f, MatchScope = SimCategoryMatchScope.ANY_BLOCK, PatternRegex = DescendingSequencesRegex }
    };
}
