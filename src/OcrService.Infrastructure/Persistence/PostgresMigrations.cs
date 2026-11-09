using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OcrService.Application.Configuration;

namespace OcrService.Infrastructure.Persistence;

/// <summary>Explicit one-shot migration entry; runtime workers never create or migrate schema.</summary>
public static class PostgresMigrations
{
    public static Task ApplyAsync(DatabaseOptions options, CancellationToken cancellationToken = default)
    {
        if (!Regex.IsMatch(options.RuntimeRole, "^[a-z][a-z0-9_]{0,62}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("A lowercase PostgreSQL runtime role is required.");
        var database = new PostgresDatabase(options);
        return database.WriteAsync(async (connection, transaction, ct) =>
        {
            await using (var role = PostgresDatabase.Command(connection, transaction, """
                SELECT EXISTS(SELECT 1 FROM pg_roles WHERE rolname=@role AND NOT rolsuper AND NOT rolcreatedb
                    AND NOT rolcreaterole AND NOT rolreplication AND NOT rolbypassrls AND rolcanlogin
                    AND rolname <> current_user)
                """, ("role", options.RuntimeRole)))
                if (!(bool)(await role.ExecuteScalarAsync(ct))!) throw new ArgumentException("A separate restricted runtime role is required.");
            await using (var bootstrap = PostgresDatabase.Command(connection, transaction, """
                SELECT pg_advisory_xact_lock(1966656836);
                CREATE SCHEMA IF NOT EXISTS ocr_service;
                REVOKE ALL ON SCHEMA ocr_service FROM PUBLIC;
                CREATE TABLE IF NOT EXISTS ocr_service.schema_migrations (
                    version integer PRIMARY KEY, digest text NOT NULL
                );
                REVOKE ALL ON ocr_service.schema_migrations FROM PUBLIC;
                """)) await bootstrap.ExecuteNonQueryAsync(ct);
            await using var stream = typeof(PostgresMigrations).Assembly.GetManifestResourceStream(
                "OcrService.Infrastructure.Persistence.Migrations.001_jobs_outbox.sql")
                ?? throw new InvalidOperationException("OCR migration resource is missing.");
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync(ct);
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
            await using var version = PostgresDatabase.Command(connection, transaction,
                "SELECT digest FROM ocr_service.schema_migrations WHERE version=1");
            var existing = await version.ExecuteScalarAsync(ct);
            if (existing is null)
            {
                await using var migration = PostgresDatabase.Command(connection, transaction, sql);
                await migration.ExecuteNonQueryAsync(ct);
                await using var record = PostgresDatabase.Command(connection, transaction,
                    "INSERT INTO ocr_service.schema_migrations(version,digest) VALUES (1,@digest)", ("digest", digest));
                await record.ExecuteNonQueryAsync(ct);
            }
            else if (!string.Equals((string)existing, digest, StringComparison.Ordinal))
                throw new InvalidDataException("OCR migration digest mismatch.");
            await using var grants = PostgresDatabase.Command(connection, transaction, $"""
                GRANT USAGE ON SCHEMA ocr_service TO "{options.RuntimeRole}";
                GRANT SELECT, INSERT ON ocr_service.jobs, ocr_service.event_identities, ocr_service.outbox TO "{options.RuntimeRole}";
                GRANT UPDATE(state, revision, lease_token, lease_owner, lease_until, outcome_body,
                    outcome_fingerprint, outcome_event_id, updated_at) ON ocr_service.jobs TO "{options.RuntimeRole}";
                GRANT UPDATE(published_at) ON ocr_service.outbox TO "{options.RuntimeRole}";
                """);
            await grants.ExecuteNonQueryAsync(ct);
            return true;
        }, cancellationToken);
    }
}
