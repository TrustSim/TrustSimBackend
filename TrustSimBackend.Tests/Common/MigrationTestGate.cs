using Microsoft.EntityFrameworkCore.Migrations;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.Tests.Common;

public static class MigrationTestGate
{
    public static Migration RequireInitialCreate()
    {
        var type = typeof(TrustSimDbContext).Assembly.GetTypes()
            .Where(t => typeof(Migration).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => new { Type = t, Id = t.GetCustomAttributes(typeof(MigrationAttribute), false).OfType<MigrationAttribute>().SingleOrDefault()?.Id })
            .Where(t => t.Id != null).OrderBy(t => t.Id).FirstOrDefault()?.Type;
        return type == null
            ? throw new InvalidOperationException("MIGRATION_GATE: No migration baseline is registered. Schema generation is not an upgrade test.")
            : (Migration)Activator.CreateInstance(type)!;
    }
}
