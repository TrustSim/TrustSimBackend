using TrustSimBackend.Domain.Entities.Sim;

namespace TrustSimBackend.Application.Features.Sim;

public static class SimCarrierSeedCatalog
{
    public static IReadOnlyList<SimCarrier> CreateCarriers() =>
    [
        new() { Id = CarrierId(1), CarrierCode = "VTT", CarrierName = "Viettel Telecom", LogoImg = "https://yourway.viettel.vn/images/logo-viettel.png" },
        new() { Id = CarrierId(2), CarrierCode = "VNP", CarrierName = "VinaPhone", LogoImg = "https://vnpt-cdn.vnpt-tsc.vn/Media/Images/24032023/logo%20vinaphone.png" },
        new() { Id = CarrierId(3), CarrierCode = "MBF", CarrierName = "MobiFone", LogoImg = "https://www.mobifone.vn/assets/source/image/logo.png" },
        new() { Id = CarrierId(4), CarrierCode = "VNM", CarrierName = "Vietnamobile", LogoImg = "https://www.vietnamobile.com.vn/storage/logo-backend.png" },
        new() { Id = CarrierId(5), CarrierCode = "RDD", CarrierName = "Wintel (Reddi)", LogoImg = "https://media.loveitopcdn.com/3807/logo-wintel-compressed.jpg" },
        new() { Id = CarrierId(6), CarrierCode = "ICT", CarrierName = "Indochina Telecom (ITelecom)", LogoImg = "https://itel.vn/logo/logo-color.svg" },
        new() { Id = CarrierId(7), CarrierCode = "GMB", CarrierName = "Gmobile", LogoImg = "https://beta.gmobile.vn/uploads/qcs/logo-svg-svg-2023041008585597pw8SwAmS.svg" },
    ];

    public static IReadOnlyList<PhonePrefix> CreatePrefixes()
    {
        var vttId = CarrierId(1);
        var vnpId = CarrierId(2);
        var mbfId = CarrierId(3);
        var vnmId = CarrierId(4);
        var rddId = CarrierId(5);
        var ictId = CarrierId(6);
        var gmbId = CarrierId(7);

        return new List<PhonePrefix>
        {
            // ─── Viettel Telecom (VTT) ──────────────────────────
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000001"), PrefixValue = "098", PrefixReputationScore = 1.50f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000002"), PrefixValue = "097", PrefixReputationScore = 1.45f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000003"), PrefixValue = "086", PrefixReputationScore = 1.25f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000008"), PrefixValue = "096", PrefixReputationScore = 1.40f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000009"), PrefixValue = "032", PrefixReputationScore = 1.10f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000010"), PrefixValue = "033", PrefixReputationScore = 1.10f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000011"), PrefixValue = "034", PrefixReputationScore = 1.10f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000012"), PrefixValue = "035", PrefixReputationScore = 1.10f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000013"), PrefixValue = "036", PrefixReputationScore = 1.10f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000014"), PrefixValue = "037", PrefixReputationScore = 1.10f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000015"), PrefixValue = "038", PrefixReputationScore = 1.10f, SimCarrierId = vttId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000016"), PrefixValue = "039", PrefixReputationScore = 1.10f, SimCarrierId = vttId },

            // ─── VinaPhone (VNP) ────────────────────────────────
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000004"), PrefixValue = "091", PrefixReputationScore = 1.45f, SimCarrierId = vnpId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000005"), PrefixValue = "088", PrefixReputationScore = 1.30f, SimCarrierId = vnpId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000017"), PrefixValue = "094", PrefixReputationScore = 1.40f, SimCarrierId = vnpId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000018"), PrefixValue = "081", PrefixReputationScore = 1.10f, SimCarrierId = vnpId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000019"), PrefixValue = "082", PrefixReputationScore = 1.10f, SimCarrierId = vnpId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000020"), PrefixValue = "083", PrefixReputationScore = 1.10f, SimCarrierId = vnpId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000021"), PrefixValue = "084", PrefixReputationScore = 1.10f, SimCarrierId = vnpId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000022"), PrefixValue = "085", PrefixReputationScore = 1.10f, SimCarrierId = vnpId },

            // ─── MobiFone (MBF) ─────────────────────────────────
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000006"), PrefixValue = "090", PrefixReputationScore = 1.50f, SimCarrierId = mbfId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000007"), PrefixValue = "079", PrefixReputationScore = 1.20f, SimCarrierId = mbfId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000023"), PrefixValue = "093", PrefixReputationScore = 1.45f, SimCarrierId = mbfId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000024"), PrefixValue = "089", PrefixReputationScore = 1.25f, SimCarrierId = mbfId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000025"), PrefixValue = "070", PrefixReputationScore = 1.15f, SimCarrierId = mbfId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000026"), PrefixValue = "076", PrefixReputationScore = 1.15f, SimCarrierId = mbfId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000027"), PrefixValue = "077", PrefixReputationScore = 1.15f, SimCarrierId = mbfId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000028"), PrefixValue = "078", PrefixReputationScore = 1.15f, SimCarrierId = mbfId },

            // ─── Vietnamobile (VNM) ─────────────────────────────
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000029"), PrefixValue = "092", PrefixReputationScore = 1.00f, SimCarrierId = vnmId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000030"), PrefixValue = "052", PrefixReputationScore = 0.95f, SimCarrierId = vnmId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000032"), PrefixValue = "056", PrefixReputationScore = 0.95f, SimCarrierId = vnmId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000033"), PrefixValue = "058", PrefixReputationScore = 0.95f, SimCarrierId = vnmId },

            // ─── Wintel - Reddi (RDD) ───────────────────────────
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000034"), PrefixValue = "055", PrefixReputationScore = 0.95f, SimCarrierId = rddId },

            // ─── ITelecom (ICT) ─────────────────────────────────
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000035"), PrefixValue = "087", PrefixReputationScore = 0.95f, SimCarrierId = ictId },

            // ─── Gmobile (GMB) ──────────────────────────────────
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000036"), PrefixValue = "099", PrefixReputationScore = 1.15f, SimCarrierId = gmbId },
            new() { Id = Guid.Parse("cb000000-0000-0000-0000-000000000037"), PrefixValue = "059", PrefixReputationScore = 0.95f, SimCarrierId = gmbId }
        };
    }

    private static Guid CarrierId(int number) => Guid.Parse($"c1000000-0000-0000-0000-{number:000000000000}");
}
