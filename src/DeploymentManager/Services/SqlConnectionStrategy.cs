using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

public sealed record SqlVerificationState(string Fingerprint, bool Verified, bool DatabaseVerified, bool Integrated, string Detail,
    string Instance, string Database, bool RequestedIntegrated)
{
    public DateTimeOffset? LastSuccessfulVerificationUtc { get; init; }
    internal long? SuccessfulTimestamp { get; init; }
}

// Provider details are deliberately not retained as an InnerException.
public sealed class SqlConnectionVerificationException : InvalidOperationException
{
    public int? ProviderNumber { get; }
    public bool SaPasswordResetEligible { get; }
    internal SqlConnectionVerificationException(string detail, int? number, bool eligible) : base(detail)
    { ProviderNumber = number; SaPasswordResetEligible = eligible; }
}

// One session state per profile. Freshness is caller-defined; credentials are never persisted.
public sealed class SqlConnectionStrategy
{
    private sealed class Session
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public SqlVerificationState? State;
    }
    private readonly ConditionalWeakTable<DeploymentProfile, Session> _sessions = new();
    private readonly byte[] _fingerprintKey = RandomNumberGenerator.GetBytes(32);
    private readonly Func<string, IEnumerable<string>> _endpoints;
    private readonly Func<SqlConnection, CancellationToken, Task> _open;
    private readonly Action<string> _report;
    private readonly TimeProvider _clock = TimeProvider.System;

    public SqlConnectionStrategy(Action<string> report, Func<string, IEnumerable<string>> endpoints,
        Func<SqlConnection, CancellationToken, Task>? open = null)
    {
        _report = report;
        _endpoints = endpoints;
        _open = open ?? ((connection, ct) => connection.OpenAsync(ct));
    }

    public string Fingerprint(DeploymentProfile profile) => Convert.ToHexString(HMACSHA256.HashData(_fingerprintKey,
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { profile.SqlInstance.Trim(), profile.DatabaseName.Trim(),
            profile.UseWindowsAuthentication.ToString(), profile.SqlUserName, profile.SqlPassword, profile.SqlCredentialConfigured.ToString(),
            FullDeployConnection(profile) }))));

    public SqlVerificationState State(DeploymentProfile profile)
    {
        var session = _sessions.GetOrCreateValue(profile);
        lock (session)
        {
            var fingerprint = Fingerprint(profile);
            if (session.State?.Fingerprint != fingerprint)
                session.State = new(fingerprint, false, false, profile.UseWindowsAuthentication, "Not verified — SQL configuration changed or new session",
                    profile.SqlInstance, profile.DatabaseName, profile.UseWindowsAuthentication);
            return session.State;
        }
    }

    internal void ShareSession(DeploymentProfile source, DeploymentProfile clone)
    {
        if (Fingerprint(source) != Fingerprint(clone)) throw new InvalidOperationException("Cannot share SQL verification across different configurations.");
        _sessions.Add(clone, _sessions.GetOrCreateValue(source));
    }

    // The speculative worker has its own session. Transfer only genuine,
    // successful evidence for the same unchanged input and never overwrite
    // an active or newer explicit verification.
    internal bool TryAdoptSuccessfulVerification(DeploymentProfile owner, DeploymentProfile probe, string expectedFingerprint, SqlVerificationState previousEvidence)
    {
        var evidence = State(probe);
        if (!evidence.Verified || evidence.SuccessfulTimestamp is not long stamp ||
            evidence.Fingerprint != expectedFingerprint || Fingerprint(owner) != expectedFingerprint) return false;
        var session = _sessions.GetOrCreateValue(owner);
        if (!session.Gate.Wait(0)) return false;
        try
        {
            lock (session)
            {
                if (Fingerprint(owner) != expectedFingerprint) return false;
                var current = State(owner);
                // Even a newer explicit failure must win over the speculative success.
                if (!ReferenceEquals(current, previousEvidence) ||
                    current.SuccessfulTimestamp is long newer && newer > stamp) return false;
                session.State = evidence with { DatabaseVerified = evidence.DatabaseVerified || current.DatabaseVerified };
                return true;
            }
        }
        finally { session.Gate.Release(); }
    }

    public bool HasRecentSuccessfulSql(DeploymentProfile profile, TimeSpan maxAge)
    {
        if (maxAge <= TimeSpan.Zero || string.IsNullOrWhiteSpace(profile.SqlInstance)
            || string.IsNullOrWhiteSpace(profile.DatabaseName)) return false;
        var session = _sessions.GetOrCreateValue(profile);
        lock (session)
        {
            var state = State(profile);
            if (!state.Verified || state.LastSuccessfulVerificationUtc is null
                || state.SuccessfulTimestamp is not { } timestamp) return false;
            // Use elapsed monotonic time so a wall-clock adjustment cannot extend freshness.
            var age = _clock.GetElapsedTime(timestamp);
            return age >= TimeSpan.Zero && age <= maxAge;
        }
    }

    public void Invalidate(DeploymentProfile profile, string reason, string? expectedFingerprint = null)
    {
        var session = _sessions.GetOrCreateValue(profile);
        lock (session)
        {
            if (expectedFingerprint is not null && Fingerprint(profile) != expectedFingerprint) return;
            session.State = State(profile) with { Verified = false, DatabaseVerified = false,
                LastSuccessfulVerificationUtc = null, SuccessfulTimestamp = null, Detail = SecretRedactor.Redact(reason) };
        }
    }

    public static string AuthName(bool integrated) => integrated ? "Windows Authentication" : "SQL Authentication";

    // 18456 state 1 is the intentionally generic client login rejection; 8 is
    // invalid password. Other states (disabled login, database access, etc.)
    // do not justify rotation. Expired/must-change passwords are explicit.
    public static bool IsPasswordRejection(int number, byte state) =>
        (number == 18456 && state is 1 or 8) || number is 18487 or 18488;

    public static bool IsIntegratedAuthenticationFailure(Exception error)
    {
        if (error is OperationCanceledException) return false;
        if (error is SqlException sql && (sql.Number == 18452 || sql.Number == 18458)) return true;
        var message = error.Message;
        return message.Contains("untrusted domain", StringComparison.OrdinalIgnoreCase)
            || message.Contains("cannot be used with Integrated authentication", StringComparison.OrdinalIgnoreCase)
            || message.Contains("SSPI context", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Integrated authentication failed", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FullDeployConnection(DeploymentProfile profile) =>
        profile.BuildMode == "Full IIS Deploy" ? profile.SqlFullDeployConnectionString : null;

    // During Full IIS Deploy the application connection has already been
    // opened successfully. All further SQL checks must use its selected
    // endpoint, authentication and transport options, not reconstructed defaults.
    private static SqlConnectionStringBuilder ExactFullDeployBuilder(DeploymentProfile profile, string database, string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!string.Equals(builder.DataSource, profile.SqlInstance, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(builder.InitialCatalog, profile.DatabaseName, StringComparison.OrdinalIgnoreCase) ||
            builder.IntegratedSecurity != profile.UseWindowsAuthentication ||
            !string.IsNullOrEmpty(builder.AttachDBFilename) || builder.UserInstance ||
            builder.Authentication != SqlAuthenticationMethod.NotSpecified ||
            (!builder.IntegratedSecurity && (!profile.SqlCredentialConfigured ||
                !string.Equals(builder.UserID, profile.SqlUserName, StringComparison.Ordinal) ||
                !string.Equals(builder.Password, profile.SqlPassword, StringComparison.Ordinal))))
            throw new InvalidOperationException("The verified Full IIS Deploy SQL connection no longer matches the selected profile.");
        SecretRedactor.Register(builder.Password);
        builder.InitialCatalog = database;
        return builder;
    }

    public string BuildConnectionString(DeploymentProfile profile, string? database = null)
        => FullDeployConnection(profile) is string exact
            ? ExactFullDeployBuilder(profile, database ?? profile.DatabaseName, exact).ConnectionString
            : Build(profile.SqlInstance, database ?? profile.DatabaseName, State(profile).Integrated, profile.SqlUserName, profile.SqlPassword).ConnectionString;

    private async Task<SqlConnection> OpenExactFullDeployAsync(DeploymentProfile profile, string database, string exact, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var builder = ExactFullDeployBuilder(profile, database, exact);
        builder.Pooling = false;
        builder.ConnectTimeout = 8;
        builder.ConnectRetryCount = 0;
        builder.PersistSecurityInfo = false;
        var connection = new SqlConnection(builder.ConnectionString);
        try { await _open(connection, ct); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    internal static SqlConnectionStringBuilder Build(string instance, string database, bool integrated, string? user, string? password,
        string applicationName = "GenericWeb.DeploymentManager", bool pooling = true, int timeout = 8)
    {
        SecretRedactor.Register(password);
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = instance, InitialCatalog = database, IntegratedSecurity = integrated,
            TrustServerCertificate = true, ConnectTimeout = timeout, MultipleActiveResultSets = true,
            ApplicationName = applicationName, Pooling = pooling, PersistSecurityInfo = false
        };
        builder["Encrypt"] = "False";
        if (!integrated) { builder.UserID = user ?? ""; builder.Password = password ?? ""; }
        return builder;
    }

    public async Task<SqlConnection> OpenAsync(DeploymentProfile profile, string database, CancellationToken ct = default)
    {
        var session = _sessions.GetOrCreateValue(profile);
        await session.Gate.WaitAsync(ct);
        SqlVerificationState? state = null;
        var integrated = profile.UseWindowsAuthentication;
        var fallbackAttempted = false;
        string? exact = null;
        try
        {
            // Configuration parsing can fail (for example, an imported null field).
            // It must remain inside the finally that releases the session gate.
            state = State(profile);
            integrated = state.Integrated;
            var instance = profile.SqlInstance;
            var user = profile.SqlUserName;
            var password = profile.SqlPassword;
            var configured = profile.SqlCredentialConfigured;
            if (!integrated && !profile.SqlCredentialConfigured) throw new InvalidOperationException("SQL Authentication requires an entered or successfully configured credential; a generated suggestion is not eligible.");
            SqlConnection connection;
            exact = FullDeployConnection(profile);
            if (exact is not null)
            {
                integrated = profile.UseWindowsAuthentication;
                // Do not invoke endpoint discovery or authentication fallback
                // after the exact application connection has been established.
                connection = await OpenExactFullDeployAsync(profile, database, exact, ct);
            }
            else
            {
                try
                {
                    connection = await OpenExplicitAsync(instance, database, integrated, user, password, ct);
                }
                catch (Exception ex) when (integrated && IsIntegratedAuthenticationFailure(ex)
                    && configured && !string.IsNullOrWhiteSpace(user) && !string.IsNullOrEmpty(password))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Fingerprint(profile) != state.Fingerprint) throw new OperationCanceledException("SQL configuration changed before fallback.");
                    ReportConnectionDiagnostic("[SQL] Windows Authentication failed (Integrated authentication). Trying configured SQL Authentication fallback.");
                    fallbackAttempted = true;
                    integrated = false;
                    connection = await OpenExplicitAsync(instance, database, false, user, password, ct);
                }
            }
            lock (session)
            {
                // A background result must never verify credentials edited during an await.
                if (ct.IsCancellationRequested || Fingerprint(profile) != state.Fingerprint
                    || !ReferenceEquals(session.State, state))
                {
                    connection.Dispose();
                    throw new OperationCanceledException("SQL configuration changed during connection; verify the current configuration.");
                }
                session.State = state with { Verified = true, Integrated = integrated,
                    LastSuccessfulVerificationUtc = _clock.GetUtcNow(), SuccessfulTimestamp = _clock.GetTimestamp(),
                    DatabaseVerified = state.DatabaseVerified || database.Equals(profile.DatabaseName, StringComparison.Ordinal),
                    Detail = AuthName(integrated) + (state.RequestedIntegrated && !integrated ? " fallback verified" : " verified") };
            }
            // A failed log subscriber must not invalidate an open connection
            // or prevent its caller from taking ownership and disposing it.
            try { _report("[SQL] " + State(profile).Detail + "; database: " + database); }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "SQL connection completion diagnostics"); }
            return connection;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var detail = SecretRedactor.Redact("SQL connection failed using " + AuthName(integrated)
                + (fallbackAttempted ? " fallback after Windows Authentication failure" : "") + ": " + ex.Message);
            lock (session)
            {
                if (state is not null && Fingerprint(profile) == state.Fingerprint) Invalidate(profile, detail);
            }
            // Preserve only typed, nonsecret evidence. A guessed message, an
            // unavailable credential, network failure or Windows login failure
            // must never initiate an automatic password change.
            var provider = ex as SqlException;
            var eligible = exact is null && state is not null && !state.RequestedIntegrated && !integrated &&
                !fallbackAttempted && database.Equals("master", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(profile.SqlUserName?.Trim(), "sa", StringComparison.OrdinalIgnoreCase) &&
                provider is not null && IsPasswordRejection(provider.Number, provider.State) &&
                Fingerprint(profile) == state.Fingerprint;
            throw new SqlConnectionVerificationException(detail, provider?.Number, eligible);
        }
        finally { session.Gate.Release(); }
    }

    // A diagnostic sink must not mask a provider error or interrupt an eligible fallback.
    private void ReportConnectionDiagnostic(string message)
    {
        try { _report(message); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            InternalDiagnostics.Record(ex, "SQL connection attempt diagnostics");
        }
    }

    // Explicit operator-requested reset/recovery is isolated from deployment verification.
    public async Task<SqlConnection> OpenExplicitAsync(string instance, string database, bool integrated, string? user, string? password,
        CancellationToken ct, string applicationName = "GenericWeb.DeploymentManager", bool pooling = true, int connectTimeout = 8)
    {
        Exception? last = null;
        foreach (var endpoint in _endpoints(instance).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var connection = new SqlConnection(Build(endpoint, database, integrated, user, password, applicationName, pooling, connectTimeout).ConnectionString);
            try { await _open(connection, ct); return connection; }
            catch (OperationCanceledException) { await connection.DisposeAsync(); throw; }
            catch (Exception ex)
            {
                await connection.DisposeAsync();
                ReportConnectionDiagnostic("[SQL] " + AuthName(integrated) + " failed: " + SecretRedactor.Redact(ex.Message));
                if (IsIntegratedAuthenticationFailure(ex) || ex is SqlException { Number: 18456 or 18487 or 18488 or 4060 }) throw;
                last = ex;
            }
        }
        throw last ?? new InvalidOperationException("No SQL endpoint configured.");
    }
}
