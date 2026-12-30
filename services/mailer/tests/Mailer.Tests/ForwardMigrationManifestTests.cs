using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Mailer.Tests;

public sealed class ForwardMigrationManifestTests(IntakeMigrationFixture fixture)
    : IClassFixture<IntakeMigrationFixture>
{
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [Fact]
    public async Task EntireVerifiedForwardChainBootstrapsTheNamedSchemaWithoutChangingPublic()
    {
        var (manifest, inputs) = ReadInputs();
        var sql = ValidateAndReadPlan(manifest, inputs);
        await fixture.ExecuteAsync("""
            CREATE TABLE public.mailer_migration_marker (id integer PRIMARY KEY);
            INSERT INTO public.mailer_migration_marker VALUES (1);
            """);
        const string publicTables = "SELECT tablename FROM pg_tables WHERE schemaname = 'public' ORDER BY tablename;";
        const string publicRoutines = """
            SELECT p.oid::regprocedure::text FROM pg_proc AS p
            JOIN pg_namespace AS n ON n.oid = p.pronamespace
            WHERE n.nspname = 'public' ORDER BY 1;
            """;
        var beforeTables = await fixture.QueryAsync(publicTables);
        var beforeRoutines = await fixture.QueryAsync(publicRoutines);

        await fixture.ExecuteAsync(
            "BEGIN; CREATE SCHEMA mailer; SET LOCAL search_path TO mailer, pg_catalog;\n" +
            string.Join("\n", sql) + "\nCOMMIT;");

        Assert.Equal(beforeTables, await fixture.QueryAsync(publicTables));
        Assert.Equal(beforeRoutines, await fixture.QueryAsync(publicRoutines));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT id FROM public.mailer_migration_marker;"));
        Assert.True(await fixture.ScalarAsync<bool>("""
            SELECT to_regclass('mailer.mailer_messages') IS NOT NULL
               AND to_regclass('mailer.mailer_delivery_events') IS NOT NULL
               AND to_regclass('mailer.mailer_portal_support_access') IS NOT NULL
               AND to_regclass('mailer.mailer_portal_session_selections') IS NOT NULL
               AND to_regprocedure('mailer.mailer_lock_feedback_attempt(uuid)') IS NOT NULL
               AND to_regprocedure('mailer.mailer_read_portal_support_case(uuid,text,text,text,uuid)') IS NOT NULL;
            """));
    }

    [Fact]
    public void MissingDuplicateOrRollbackMigrationCannotEnterTheForwardPlan()
    {
        var (manifest, inputs) = ReadInputs();
        Assert.Throws<InvalidDataException>(() =>
            ValidateAndReadPlan(manifest with { Forward = manifest.Forward.Skip(1).ToArray() }, inputs));
        Assert.Throws<InvalidDataException>(() =>
            ValidateAndReadPlan(manifest with { Forward = [.. manifest.Forward, manifest.Forward[0]] }, inputs));
        var rollback = Assert.Single(manifest.RollbackOnly);
        Assert.Throws<InvalidDataException>(() =>
            ValidateAndReadPlan(manifest with
            {
                Forward = [.. manifest.Forward, new Migration(rollback, Hash(inputs[rollback]))],
                RollbackOnly = [],
            }, inputs));
    }

    [Fact]
    public void ChangedSqlAndUnlistedSqlAreRejectedBeforeExecution()
    {
        var (manifest, inputs) = ReadInputs();
        var file = manifest.Forward[0].File;
        var changed = new Dictionary<string, string>(inputs, StringComparer.Ordinal)
        {
            [file] = inputs[file] + "\n-- altered fixture bytes",
        };
        Assert.Throws<InvalidDataException>(() => ValidateAndReadPlan(manifest, changed));

        var extra = new Dictionary<string, string>(inputs, StringComparer.Ordinal)
        {
            ["999_unreviewed.sql"] = "SELECT 1;",
        };
        Assert.Throws<InvalidDataException>(() => ValidateAndReadPlan(manifest, extra));
    }

    private static (Manifest Manifest, Dictionary<string, string> Inputs) ReadInputs()
    {
        var directory = IntakeMigrationFixture.FindMigrationsDirectory();
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(directory, "forward-migrations.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (manifest is not { Version: 1, HashMode: "sha256-utf8-lf", Forward.Length: > 0, RollbackOnly: not null })
            throw new InvalidDataException("Invalid forward migration manifest.");

        var inputs = Directory.EnumerateFiles(directory, "*.sql", SearchOption.TopDirectoryOnly)
            .ToDictionary(path => Path.GetFileName(path),
                path => StrictUtf8.GetString(File.ReadAllBytes(path)).Replace("\r\n", "\n", StringComparison.Ordinal),
                StringComparer.Ordinal);
        return (manifest, inputs);
    }

    private static string[] ValidateAndReadPlan(Manifest manifest, IReadOnlyDictionary<string, string> inputs)
    {
        var expectedForward = inputs.Keys.Where(file => !file.EndsWith("_down.sql", StringComparison.Ordinal));
        var expectedRollback = inputs.Keys.Where(file => file.EndsWith("_down.sql", StringComparison.Ordinal));
        if (!manifest.Forward.Select(entry => entry.File).Order(StringComparer.Ordinal)
                .SequenceEqual(expectedForward.Order(StringComparer.Ordinal), StringComparer.Ordinal) ||
            !manifest.RollbackOnly.Order(StringComparer.Ordinal)
                .SequenceEqual(expectedRollback.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("The migration manifest does not match the SQL file inventory.");

        var sql = new string[manifest.Forward.Length];
        for (var index = 0; index < sql.Length; index++)
        {
            var entry = manifest.Forward[index];
            sql[index] = inputs[entry.File];
            if (!string.Equals(Hash(sql[index]), entry.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"Migration checksum mismatch for {entry.File}.");
        }

        return sql;
    }

    private static string Hash(string sql) => Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(sql)));

    private sealed record Manifest(int Version, string HashMode, Migration[] Forward, string[] RollbackOnly);

    private sealed record Migration(string File, string Sha256);
}
