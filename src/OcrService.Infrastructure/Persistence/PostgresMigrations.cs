using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OcrService.Application.Configuration;

namespace OcrService.Infrastructure.Persistence;

/// <summary>Explicit one-shot migration entry; runtime workers never create or migrate schema.</summary>
public static class PostgresMigrations
{
    /// <summary>Opt-in additive provider migration. Local-only migration behavior is unchanged.</summary>
    public static async Task ApplyProviderExecutionAsync(DatabaseOptions options, CheckpointStorageOptions storage,
        CancellationToken cancellationToken = default)
    {
        if (!storage.IsValid()) throw new ArgumentException("Finite checkpoint storage capacity is required.", nameof(storage));
        await ApplyAsync(options, cancellationToken);
        var database = new PostgresDatabase(options);
        await database.WriteAsync(async (connection, transaction, ct) =>
        {
            await using (var ownership = PostgresDatabase.Command(connection, transaction,
                "SELECT pg_advisory_xact_lock(1966656836)")) await ownership.ExecuteNonQueryAsync(ct);
            await using var stream = typeof(PostgresMigrations).Assembly.GetManifestResourceStream(
                "OcrService.Infrastructure.Persistence.Migrations.002_provider_execution.sql")
                ?? throw new InvalidOperationException("Provider migration resource is missing.");
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync(ct);
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
            await using var version = PostgresDatabase.Command(connection, transaction,
                "SELECT digest FROM ocr_service.schema_migrations WHERE version=2");
            var existing = await version.ExecuteScalarAsync(ct);
            if (existing is null)
            {
                await using (var migration = PostgresDatabase.Command(connection, transaction, sql)) await migration.ExecuteNonQueryAsync(ct);
                await using var record = PostgresDatabase.Command(connection, transaction,
                    "INSERT INTO ocr_service.schema_migrations(version,digest) VALUES (2,@digest)", ("digest", digest));
                await record.ExecuteNonQueryAsync(ct);
                await using var capacity = PostgresDatabase.Command(connection, transaction, """
                    INSERT INTO ocr_service.checkpoint_capacity(maximum_bytes,maximum_execution_bytes,maximum_payload_bytes,terminal_retention_seconds)
                    VALUES (@total,@execution,@payload,@retention)
                    """, ("total", storage.MaximumRetainedBytes), ("execution", storage.MaximumBytesPerExecution),
                    ("payload", storage.MaximumPayloadBytes), ("retention", storage.TerminalRetentionSeconds));
                await capacity.ExecuteNonQueryAsync(ct);
            }
            else if (!string.Equals((string)existing, digest, StringComparison.Ordinal))
                throw new InvalidDataException("Provider migration digest mismatch.");
            await using (var capacity = PostgresDatabase.Command(connection, transaction, """
                SELECT maximum_bytes=@total AND maximum_execution_bytes=@execution AND maximum_payload_bytes=@payload AND terminal_retention_seconds=@retention
                FROM ocr_service.checkpoint_capacity WHERE singleton
                """, ("total", storage.MaximumRetainedBytes), ("execution", storage.MaximumBytesPerExecution),
                ("payload", storage.MaximumPayloadBytes), ("retention", storage.TerminalRetentionSeconds)))
                if (await capacity.ExecuteScalarAsync(ct) is not true)
                    throw new InvalidDataException("Checkpoint capacity changes require an explicit maintenance operation.");
            await using var grants = PostgresDatabase.Command(connection, transaction, $"""
                GRANT SELECT ON ocr_service.checkpoint_capacity TO "{options.RuntimeRole}";
                GRANT SELECT,INSERT ON ocr_service.provider_executions,ocr_service.provider_payloads TO "{options.RuntimeRole}";
                GRANT UPDATE(phase,next_due_at,revision,progress_json,requires_review,cleanup_eligible,reservation_bytes)
                    ON ocr_service.provider_executions TO "{options.RuntimeRole}";
                GRANT DELETE ON ocr_service.provider_payloads TO "{options.RuntimeRole}";
                """);
            await grants.ExecuteNonQueryAsync(ct);
            return true;
        }, cancellationToken);
        await ApplyProviderRateAsync(database, options.RuntimeRole, cancellationToken);
    }

    private static Task ApplyProviderRateAsync(PostgresDatabase database, string runtimeRole, CancellationToken cancellationToken) =>
        database.WriteAsync(async (connection, transaction, ct) =>
        {
            await using (var ownership = PostgresDatabase.Command(connection, transaction,
                "SELECT pg_advisory_xact_lock(1966656836)")) await ownership.ExecuteNonQueryAsync(ct);
            await using var stream = typeof(PostgresMigrations).Assembly.GetManifestResourceStream(
                "OcrService.Infrastructure.Persistence.Migrations.003_provider_rate.sql") ?? throw new InvalidDataException("Provider rate migration is missing.");
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync(ct);
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
            await using var version = PostgresDatabase.Command(connection, transaction,
                "SELECT digest FROM ocr_service.schema_migrations WHERE version=3");
            var existing = await version.ExecuteScalarAsync(ct);
            if (existing is null)
            {
                await using (var migration = PostgresDatabase.Command(connection, transaction, sql)) await migration.ExecuteNonQueryAsync(ct);
                await using var record = PostgresDatabase.Command(connection, transaction,
                    "INSERT INTO ocr_service.schema_migrations(version,digest) VALUES (3,@digest)", ("digest", digest));
                await record.ExecuteNonQueryAsync(ct);
            }
            else if ((string)existing != digest) throw new InvalidDataException("Provider rate migration integrity mismatch.");
            await using var grants = PostgresDatabase.Command(connection, transaction,
                $"GRANT SELECT,INSERT,UPDATE ON ocr_service.provider_rate TO \"{runtimeRole}\";");
            await grants.ExecuteNonQueryAsync(ct);
            return true;
        }, cancellationToken);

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
