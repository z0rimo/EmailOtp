using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using EmailOtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace EmailOtp.EntityFramework;

/// <summary>
/// EF Core <see cref="IEmailOtpStore"/> implementation. <typeparamref name="TContext"/> is the consumer
/// DbContext that registered the <see cref="EmailOtpChallenge"/> mapping via
/// <see cref="ModelBuilderExtensions.AddEmailOtp(ModelBuilder, string, string)"/>.
///
/// Concurrency is built on the rotated <see cref="EmailOtpChallenge.RowVersion"/> token plus the filtered
/// unique index on (Email, Purpose) WHERE Status = Active. Verify/invalidate load the current row, apply
/// their change, and save under the token; a conflict reloads and retries (bounded). Activation supersedes
/// the old active and promotes the pending atomically inside one transaction (rollback restores the old
/// active if anything fails). On SQLite the transaction is BEGIN IMMEDIATE, taking write ownership at BEGIN,
/// so two overlapping activations serialize there instead of hitting the shared→exclusive lock-upgrade
/// deadlock. An unresolved conflict surfaces as <see cref="EmailOtpConcurrencyException"/> — never as a normal
/// result. Only recognized unique-index / transient-lock / concurrency failures are retried (bounded, with
/// jitter); other database errors propagate unchanged. They are recognized by the provider's error number or
/// SQLSTATE, never by message text, which servers localize.
///
/// Two things are deliberately not left to the environment. Slot identity is ordinal: a row the database matched
/// under its own collation is used only if its email and purpose equal the requested ones exactly, and a code is
/// not issued if the database stored either of them differently. And saving does not depend on the consumer's
/// change-tracking settings: changes are tracked and detected here, and if EF's own result is not clear-cut (zero
/// rows, not accepted, undone, dropped from the tracker) the row is read back.
///
/// Limits. EF's own report of a save or a conflict is trusted. The application can defeat the attempt cap and
/// one-time use with
/// - an interceptor that suppresses concurrency exceptions;
/// - an override that reports a save it skipped or rolled back;
/// - an override that overwrites a conflicting row ("client wins"), which can turn a used code active again;
/// - an interceptor that reloads our row once the save has started;
/// - row versions that are predictable (e.g. incremented), if an override or interceptor also skips our save or
///   rolls it back, even without claiming otherwise, and another request then writes the same version.
/// Apart from the last case, an override may reload rows and save again, or swallow the exception.
///
/// Calls inside a transaction the caller opened are refused (see <see cref="RejectCallerTransactionAsync"/>). On
/// PostgreSQL, a transaction opened without EF Core is not detected: verifying inside one and rolling it back also
/// undoes the counted attempt or the use of the code, which then works again.
///
/// Expiry is checked before a verification saves. If that save waits for a lock, a correct code can still be accepted
/// after it expired, by as long as the save waited. (Checking again before a commit would need a transaction of our
/// own, which overrides that open their own cannot share.) Activation, which runs in a transaction anyway, checks its
/// delivery deadline again right before committing.
///
/// Other failures are only ever on the strict side: the cap holds and a code works once, but a saved change is not
/// reported as such.
/// - A cancellation or exception raised once the write has reached the database still surfaces.
/// - One wrong code may be counted more than once, or a correct one consumed and reported as not found, if a
///   retrying execution strategy repeats a save whose response was lost, or if another attempt or a deadlock gets in
///   before a read-back. The same happens, and issuing fails, if the application replaces RowVersion and the store
///   cannot tell which version was written: EF did not report the save as successful (an interceptor threw after the
///   write, or the override wrote without EF), a hook replaced the version again after the save, or a nested save
///   threw while starting.
/// - A hook that sets RowVersion back to its old value makes every change look unsaved, so no code can be issued.
/// </summary>
internal sealed class EfEmailOtpStore<TContext> : IEmailOtpStore, IEmailOtpHashMatchingStore
    where TContext : DbContext
{
    private const int MaxRetries = 8;

    private readonly TContext _db;
    private readonly TimeProvider _clock;

    public EfEmailOtpStore(TContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    private DbSet<EmailOtpChallenge> Set => _db.Set<EmailOtpChallenge>();

    /// <summary>
    /// Refuses to issue, activate, end or verify a code inside a transaction the caller opened. Rolling such a
    /// transaction back would undo a counted attempt, the use of a code, or the activation or end the issuer recorded
    /// on its ticket. Checked before anything is read, written or sent. See <see cref="CallerTransactionCheck"/> for
    /// what each provider can see; a check that cannot be made refuses too.
    /// </summary>
    private Task RejectCallerTransactionAsync(CancellationToken cancellationToken)
        => CallerTransactionCheck.EnsureNoneAsync(_db, cancellationToken);

    public async Task CreatePendingAsync(
        EmailOtpPendingChallenge challenge, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        // An empty id would let EF Core make one up, so the row would not be the one the caller asked for.
        if (challenge.Id == Guid.Empty)
            throw new ArgumentException("The challenge id must not be empty.", nameof(challenge));
        await RejectCallerTransactionAsync(cancellationToken);

        // Before anything is saved or mailed: on SQL Server the table must have the structure the mapping expects, and
        // on PostgreSQL Email and Purpose must compare as plain strings. Each check returns at once on other providers.
        await SqlServerSchemaCheck.EnsureAsync(_db, cancellationToken);
        await PostgreSqlSchemaCheck.EnsureAsync(_db, cancellationToken);

        // A pending row is not Active, so it never collides with the filtered unique index — a plain insert.
        var now = _clock.GetUtcNow();
        var entity = new EmailOtpChallenge
        {
            Id = challenge.Id,
            Email = challenge.Email,
            Purpose = challenge.Purpose,
            CodeHash = challenge.CodeHash,
            ExpiresAt = challenge.DeliveryDeadline, // pre-activation/delivery deadline until promoted
            CreatedAt = challenge.CreatedAt,
            UpdatedAt = now,
            AttemptCount = 0,
            Status = EmailOtpChallengeStatus.PendingDelivery,
            RowVersion = NewToken(),
        };
        Set.Add(entity);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            Detach(entity);
        }

        // Read the row back before anything is mailed. A column that cannot hold the address (non-Unicode, or
        // converted on the way in) stores another string, and the mailed code would then verify that address.
        var stored = await Set.AsNoTracking().IgnoreQueryFilters()
            .Where(c => c.Id == entity.Id)
            .Select(c => new { c.Email, c.Purpose })
            .FirstOrDefaultAsync(cancellationToken) ?? throw NotPersisted();
        if (!IsSameSlot(stored.Email, stored.Purpose, challenge.Email, challenge.Purpose))
            throw new ArgumentException(
                "The email or purpose did not come back from the database as it was written, so no code was issued. " +
                "The column (non-Unicode, fixed-length) or its mapping (a value converter) changes such values.",
                nameof(challenge));
    }

    public async Task<EmailOtpActivationResult> ActivateAsync(
        Guid challengeId, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        if (lifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Activation lifetime must be positive.");
        await RejectCallerTransactionAsync(cancellationToken);

        // The mail is already out, so everything that can be repeated safely is repeated here rather than by the
        // caller. A retrying execution strategy only accepts a transaction it can replay as a whole; inside a
        // strategy the caller is already running, this one steps aside and runs the delegate once.
        var pendingExpiry = new StrongBox<DateTimeOffset?>();
        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(
            ct => ActivateCoreAsync(challengeId, lifetime, pendingExpiry, ct), cancellationToken);
    }

    /// <summary>
    /// The replayable part of activation. <paramref name="pendingExpiry"/> keeps, across replays, the expiry the
    /// row had while pending. Only a promotion changes it, so a different value proves that one was committed.
    /// </summary>
    private async Task<EmailOtpActivationResult> ActivateCoreAsync(
        Guid challengeId, TimeSpan lifetime, StrongBox<DateTimeOffset?> pendingExpiry, CancellationToken cancellationToken)
    {
        // Atomic supersede-and-promote inside one transaction (rollback restores the old active if anything
        // fails, so a failed replacement never leaves the slot with no active code). On SQLite the transaction
        // is BEGIN IMMEDIATE: write ownership is taken at BEGIN, so two overlapping activations serialize there
        // instead of hitting the shared->exclusive lock-upgrade deadlock. Recognized concurrency/unique/
        // transient-lock failures roll back and retry (bounded, with jitter). A commit that fails for any other
        // reason may still have reached the server, so it is settled once by looking at the row again; anything
        // else propagates.
        var settled = false;
        // The rows loaded here, to stop tracking them at the end. Rows the caller tracks for other reasons stay.
        var loaded = new List<EmailOtpChallenge>();
        for (var attempt = 0; ; attempt++)
        {
            // Acquire the transaction inside the try so a busy/locked failure on BEGIN IMMEDIATE — the most
            // likely contention point for overlapping activations — is also classified for bounded retry.
            IDbContextTransaction? tx = null;
            DbTransaction? sqliteTx = null;
            var openedConnection = false;
            var committing = false;
            try
            {
                (tx, sqliteTx, openedConnection) = await BeginActivationTransactionAsync(cancellationToken);

                var pending = await Set.AsTracking().FirstOrDefaultAsync(c => c.Id == challengeId, cancellationToken);
                if (pending is not null)
                    loaded.Add(pending);
                if (pending is null || pending.Status != EmailOtpChallengeStatus.PendingDelivery)
                {
                    await tx.RollbackAsync(cancellationToken);
                    // Already activated — idempotent. That includes a code whose commit response was lost and that
                    // has since been used, locked or replaced; a row that ended while pending keeps its expiry.
                    if (pending is not null && (pending.Status == EmailOtpChallengeStatus.Active
                            || (pendingExpiry.Value is { } before && pending.ExpiresAt != before)))
                        return new EmailOtpActivationResult(pending.ExpiresAt);
                    throw new EmailOtpActivationException("Challenge could not be activated (no longer pending).");
                }

                pendingExpiry.Value = pending.ExpiresAt;

                // First deadline check. The saves below may still wait for locks (not on SQLite, where BEGIN IMMEDIATE
                // already holds write ownership), so the deadline is checked again right before the commit.
                var now = _clock.GetUtcNow();
                if (now >= pending.ExpiresAt)
                {
                    // Deadline passed: expire the stale pending and do NOT supersede the current active — a
                    // delayed older request must never invalidate a newer, still-valid active code.
                    pending.Status = EmailOtpChallengeStatus.Expired;
                    pending.UpdatedAt = now;
                    pending.RowVersion = NewToken();
                    await SaveAsync(pending, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    throw new EmailOtpActivationException(
                        "Challenge could not be activated: its pending-delivery deadline has passed. Request a new code.");
                }

                // Matched with the database's own comparison on purpose: the unique index uses the same one, so a
                // row it considers equal has to give up the slot even if its email differs ordinally. Refusing
                // instead would let whoever holds such a row block the slot after the mail has been sent. The two
                // never verify each other — VerifyAsync compares ordinally.
                var existing = await Set
                    .AsTracking()
                    .Where(c => c.Email == pending.Email
                             && c.Purpose == pending.Purpose
                             && c.Status == EmailOtpChallengeStatus.Active)
                    .ToListAsync(cancellationToken);
                loaded.AddRange(existing);

                // A code issued later than this one is already active: this activation arrived late. Keep the newer
                // code and end this one, so an older request can never replace a newer code. Only a row for exactly
                // the same email and purpose counts; one the database matched only under its own comparison still
                // gives up the slot, for the reason above.
                if (existing.Any(c => IsSameSlot(c.Email, c.Purpose, pending.Email, pending.Purpose)
                                      && IsIssuedLater(c, pending)))
                {
                    pending.Status = EmailOtpChallengeStatus.Superseded;
                    pending.UpdatedAt = now;
                    pending.RowVersion = NewToken();
                    await SaveAsync(pending, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    throw new EmailOtpActivationException(
                        "Challenge could not be activated: a code issued later is already active. Use that code.");
                }

                // Not tracked while an old row is saved, so that the consumer's hooks for that save cannot change it.
                if (existing.Count > 0)
                    Detach(pending);
                foreach (var c in existing)
                {
                    c.Status = EmailOtpChallengeStatus.Superseded;
                    c.UpdatedAt = now;
                    c.RowVersion = NewToken();
                    await SaveAsync(c, cancellationToken);
                }

                if (existing.Count > 0)
                {
                    // Loaded again rather than attached: the consumer's model may hold values the entity does not
                    // (e.g. a shadow concurrency token). The new load also brings the current RowVersion, so a row
                    // that ended in the meantime is only recognized by its status.
                    pending = await Set.AsTracking().FirstOrDefaultAsync(c => c.Id == challengeId, cancellationToken);
                    if (pending is not null)
                        loaded.Add(pending);
                    if (pending is null || pending.Status != EmailOtpChallengeStatus.PendingDelivery)
                        throw new DbUpdateConcurrencyException("The challenge was changed by another operation.");
                }

                pending.Status = EmailOtpChallengeStatus.Active;
                pending.UpdatedAt = now;
                pending.ExpiresAt = now + lifetime;
                pending.RowVersion = NewToken();
                await SaveAsync(pending, cancellationToken);

                // The saves may have waited for locks. If the deadline passed meanwhile, undo them and read the row
                // again, which then expires it and keeps the current active code.
                if (_clock.GetUtcNow() >= pendingExpiry.Value)
                {
                    await tx.RollbackAsync(cancellationToken);
                    continue;
                }

                committing = true;
                await tx.CommitAsync(cancellationToken);
                return new EmailOtpActivationResult(pending.ExpiresAt);
            }
            catch (Exception ex) when (
                ex is DbUpdateConcurrencyException || IsUniqueViolation(ex) || IsDeadlock(ex) || IsSqliteBusy(ex))
            {
                if (tx is not null)
                    await SafeRollbackAsync(tx, cancellationToken);
                if (attempt >= MaxRetries - 1)
                    throw new EmailOtpConcurrencyException("Activation could not complete due to repeated conflicts.");
                await JitterAsync(cancellationToken);
            }
            catch (Exception) when (committing && !settled)
            {
                settled = true;
                await SafeRollbackAsync(tx!, cancellationToken);
            }
            finally
            {
                foreach (var c in loaded)
                    Detach(c);
                loaded.Clear();
                if (tx is not null)
                    await tx.DisposeAsync();
                if (sqliteTx is not null)
                    await sqliteTx.DisposeAsync();
                if (openedConnection)
                    await _db.Database.CloseConnectionAsync();
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="other"/> was issued after <paramref name="challenge"/>: a strictly later
    /// <see cref="EmailOtpChallenge.CreatedAt"/>. With the same time (a clock that did not advance, as a fixed clock in
    /// tests) the activation that comes later replaces the other, as it always did.
    /// </summary>
    internal static bool IsIssuedLater(EmailOtpChallenge other, EmailOtpChallenge challenge)
        => other.CreatedAt > challenge.CreatedAt;

    public Task<EmailOtpStoreVerificationResult> VerifyAsync(
        string email, string purpose, byte[] candidateHash,
        int maxAttempts, CancellationToken cancellationToken = default)
        => VerifyAsync(email, purpose, new HashMatcher(candidateHash), maxAttempts, cancellationToken);

    /// <summary>
    /// Verifies with <paramref name="matcher"/>, called once on the active row of exactly this slot in each attempt.
    /// An attempt that conflicts writes nothing and is repeated on the row read again, so it is counted once.
    /// </summary>
    public async Task<EmailOtpStoreVerificationResult> VerifyAsync(
        string email, string purpose, IEmailOtpCodeMatcher matcher,
        int maxAttempts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matcher);
        await RejectCallerTransactionAsync(cancellationToken);
        for (var retry = 0; retry < MaxRetries; retry++)
        {
            try
            {
                if (await TryVerifyAsync(email, purpose, matcher, maxAttempts, cancellationToken) is { } result)
                    return result;
                // Conflict → reload and retry; never report an uncounted attempt as a normal result.
            }
            catch (Exception ex) when (CanRetryDeadlock(ex))
            {
                // The server rolled the attempt back, so nothing was counted: reload and count it once. The row is
                // no longer tracked; saving stops tracking it either way.
                await JitterAsync(cancellationToken);
            }
        }

        throw new EmailOtpConcurrencyException(
            "Verification could not complete due to repeated concurrency conflicts. Please try again.");
    }

    /// <summary>One read-and-transition attempt; null on a concurrency conflict (nothing was written).</summary>
    private async Task<EmailOtpStoreVerificationResult?> TryVerifyAsync(
        string email, string purpose, IEmailOtpCodeMatcher matcher, int maxAttempts,
        CancellationToken cancellationToken)
    {
        var c = await Set.AsTracking().FirstOrDefaultAsync(
            x => x.Email == email && x.Purpose == purpose && x.Status == EmailOtpChallengeStatus.Active,
            cancellationToken);

        if (c is null)
            return new EmailOtpStoreVerificationResult(EmailOtpStoreVerificationOutcome.NotFound, 0);

        // The database may consider different strings equal (case, width, ß/ss, ignorable characters). Such a
        // row was issued to someone else's address: leave it untouched and count nothing against it.
        if (!IsSameSlot(c.Email, c.Purpose, email, purpose))
        {
            Detach(c);
            return new EmailOtpStoreVerificationResult(EmailOtpStoreVerificationOutcome.NotFound, 0);
        }

        // Read the clock here, immediately before the transition, on every retry. A save that then waits for a lock
        // can still commit after the expiry; see the limits above.
        var now = _clock.GetUtcNow();
        if (c.ExpiresAt <= now)
        {
            c.Status = EmailOtpChallengeStatus.Expired;
            c.UpdatedAt = now;
            c.RowVersion = NewToken();
            if (await TrySaveAsync(c, cancellationToken))
                return new EmailOtpStoreVerificationResult(EmailOtpStoreVerificationOutcome.Expired, c.AttemptCount);
            return null;
        }

        if (matcher.Matches(c.CodeHash))
        {
            c.Status = EmailOtpChallengeStatus.Verified;
            c.UpdatedAt = now;
            c.RowVersion = NewToken();
            if (await TrySaveAsync(c, cancellationToken))
                return new EmailOtpStoreVerificationResult(EmailOtpStoreVerificationOutcome.Success, c.AttemptCount);
            return null;
        }

        var newCount = c.AttemptCount + 1;
        var locked = newCount >= maxAttempts;
        c.AttemptCount = newCount;
        c.UpdatedAt = now;
        if (locked)
            c.Status = EmailOtpChallengeStatus.Locked;
        c.RowVersion = NewToken();
        if (await TrySaveAsync(c, cancellationToken))
            return new EmailOtpStoreVerificationResult(
                locked ? EmailOtpStoreVerificationOutcome.MaxAttemptsExceeded : EmailOtpStoreVerificationOutcome.CodeMismatch,
                newCount);
        return null;
    }

    /// <summary>The comparison of <see cref="IEmailOtpStore.VerifyAsync"/>: one hash, compared in fixed time.</summary>
    private sealed class HashMatcher(byte[] candidateHash) : IEmailOtpCodeMatcher
    {
        public bool Matches(ReadOnlySpan<byte> storedHash)
            => CryptographicOperations.FixedTimeEquals(storedHash, candidateHash);
    }

    public async Task InvalidateAsync(
        Guid challengeId, EmailOtpStoreInvalidationReason reason, CancellationToken cancellationToken = default)
    {
        await RejectCallerTransactionAsync(cancellationToken);
        for (var retry = 0; retry < MaxRetries; retry++)
        {
            try
            {
                var c = await Set.AsTracking().FirstOrDefaultAsync(x => x.Id == challengeId, cancellationToken);
                if (c is null
                    || c.Status is not (EmailOtpChallengeStatus.Active or EmailOtpChallengeStatus.PendingDelivery))
                {
                    Detach(c); // idempotent: already terminal (or gone)
                    return;
                }

                c.Status = MapStatus(reason);
                c.UpdatedAt = _clock.GetUtcNow();
                c.RowVersion = NewToken();
                if (await TrySaveAsync(c, cancellationToken))
                    return;
                // Conflict → reload and retry until the transition lands or the row is confirmed non-active.
            }
            catch (Exception ex) when (CanRetryDeadlock(ex))
            {
                await JitterAsync(cancellationToken);
            }
        }

        throw new EmailOtpConcurrencyException(
            "Invalidation could not complete due to repeated concurrency conflicts.");
    }

    // One DELETE statement, through EF so that the application's query filters apply. Not called directly: the net8.0
    // build must also work with EF Core 9, which moved the method (see ExecuteDeleteMethod).
    public async Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
        => await ExecuteDeleteMethod.Get()(Set.Where(c => c.ExpiresAt <= now), cancellationToken);

    /// <summary>
    /// Begins the activation transaction. On SQLite it is an IMMEDIATE transaction (write lock acquired at
    /// BEGIN) so overlapping activations serialize there instead of deadlocking on a shared→exclusive upgrade;
    /// other providers use a normal transaction. Returns the EF transaction, the underlying ADO.NET transaction
    /// (SQLite only — caller disposes it), and whether the connection was opened here (caller closes it). On
    /// any failure it cleans up what it acquired and rethrows, so the caller's classified retry can handle a
    /// busy/locked BEGIN.
    /// </summary>
    private async Task<(IDbContextTransaction Tx, DbTransaction? SqliteTx, bool OpenedConnection)>
        BeginActivationTransactionAsync(CancellationToken cancellationToken)
    {
        if (!string.Equals(_db.Database.ProviderName, "Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal))
            return (await _db.Database.BeginTransactionAsync(cancellationToken), null, false);

        var opened = false;
        DbTransaction? sqliteTx = null;
        try
        {
            await _db.Database.OpenConnectionAsync(cancellationToken);
            opened = true;
            var conn = _db.Database.GetDbConnection();
            var beginImmediate = conn.GetType().GetMethod("BeginTransaction", new[] { typeof(IsolationLevel), typeof(bool) })
                ?? throw new InvalidOperationException("SqliteConnection.BeginTransaction(IsolationLevel, bool) not found.");
            // Reflection avoids a hard Microsoft.Data.Sqlite dependency; a busy/locked SqliteException surfaces
            // wrapped in TargetInvocationException, which IsSqliteBusy recognizes by walking the chain.
            sqliteTx = (DbTransaction)beginImmediate.Invoke(conn, new object[] { IsolationLevel.Serializable, false })!;
            var tx = await _db.Database.UseTransactionAsync(sqliteTx, cancellationToken)
                     ?? throw new InvalidOperationException("Failed to adopt the SQLite immediate transaction.");
            return (tx, sqliteTx, true);
        }
        catch
        {
            if (sqliteTx is not null) await sqliteTx.DisposeAsync();
            if (opened) await _db.Database.CloseConnectionAsync();
            throw;
        }
    }

    private static async Task SafeRollbackAsync(IDbContextTransaction tx, CancellationToken cancellationToken)
    {
        try { await tx.RollbackAsync(cancellationToken); }
        catch { /* transaction may already be aborted; nothing to undo */ }
    }

    /// <summary>Saves the single tracked change; returns false on a concurrency conflict (caller reloads).</summary>
    private async Task<bool> TrySaveAsync(EmailOtpChallenge tracked, CancellationToken cancellationToken)
    {
        try
        {
            await SaveAsync(tracked, cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    /// <summary>Breaks the symmetry between callers that keep colliding.</summary>
    private static Task JitterAsync(CancellationToken cancellationToken)
        => Task.Delay(Random.Shared.Next(5, 30), cancellationToken);

    /// <summary>
    /// Saves a modified row whose <see cref="EmailOtpChallenge.RowVersion"/> was rotated, then stops tracking it.
    /// Returns if the change was written, as reported by EF or, when that is unclear, by the row itself. Throws
    /// <see cref="DbUpdateConcurrencyException"/> if another change got there first, and
    /// <see cref="InvalidOperationException"/> if the context did not write it.
    /// </summary>
    private async Task SaveAsync(EmailOtpChallenge entity, CancellationToken cancellationToken)
    {
        var entry = _db.Entry(entity);

        var version = entry.Property(c => c.RowVersion);

        // A consumer's override may handle a failed save itself, reload rows or save more than once. Neither its
        // result nor the row then shows whose change was written, but EF still reports each save. So a version that
        // is not the one set by the store (an interceptor or the database may replace it) counts as ours only if a
        // save that started with our change pending succeeded with it. A conflict on our row is always a conflict.
        //
        // Saves can be nested. One that throws while starting is not reported as ended and leaves its answer on the
        // stack for the save around it, whose version is then not recorded. The reverse, a foreign version taken for
        // ours, cannot happen: only the store changes the row, so our change is pending in a nested save only if it
        // was in the outer one.
        var pendingAtStart = new Stack<bool>();
        byte[]? savedVersion = null;
        var failed = false;
        var conflicted = false;
        void OnSaving(object? sender, SavingChangesEventArgs args) => pendingAtStart.Push(entry.State == EntityState.Modified);
        void OnSaved(object? sender, SavedChangesEventArgs args)
        {
            if (pendingAtStart.TryPop(out var ours) && ours)
                savedVersion = version.CurrentValue.AsSpan().ToArray();
        }
        void OnSaveFailed(object? sender, SaveChangesFailedEventArgs args)
        {
            pendingAtStart.TryPop(out _);
            failed = true;
            conflicted |= args.Exception is DbUpdateConcurrencyException ex
                          && ex.Entries.Any(e => ReferenceEquals(e.Entity, entity));
        }

        _db.SavingChanges += OnSaving;
        _db.SavedChanges += OnSaved;
        _db.SaveChangesFailed += OnSaveFailed;
        try
        {
            entry.DetectChanges(); // the consumer may have turned automatic detection off
            if (entry.State != EntityState.Modified)
                throw NotPersisted();
            // Copies, here and above: a hook may overwrite the arrays in place.
            var previousVersion = version.OriginalValue.AsSpan().ToArray();
            var newVersion = version.CurrentValue.AsSpan().ToArray();

            var written = await _db.SaveChangesAsync(cancellationToken);

            if (conflicted)
                throw new DbUpdateConcurrencyException("The challenge was changed by another operation.");

            // The old value usually means that a hook reset the entry and so undid our change; a hook that pins the
            // version to its old value is not told apart from that.
            if (savedVersion.AsSpan().SequenceEqual(previousVersion))
                savedVersion = null;

            // After a failure even a save that succeeded may have been rolled back with it.
            if (!failed && savedVersion is not null && written > 0 && entry.State == EntityState.Unchanged)
                return;

            // The consumer's override or interceptor makes the outcome unclear, so ask the database. Not
            // cancellable: if the change was written, the caller has to learn that.
            var storedVersion = await Set.AsNoTracking().IgnoreQueryFilters()
                .Where(c => c.Id == entity.Id)
                .Select(c => c.RowVersion)
                .FirstOrDefaultAsync(CancellationToken.None);
            if (storedVersion is not null && (storedVersion.AsSpan().SequenceEqual(newVersion)
                    || (savedVersion is not null && storedVersion.AsSpan().SequenceEqual(savedVersion))))
                return;
            if (storedVersion is not null && storedVersion.AsSpan().SequenceEqual(previousVersion))
                throw NotPersisted();
            throw new DbUpdateConcurrencyException("The challenge was changed by another operation.");
        }
        finally
        {
            _db.SavingChanges -= OnSaving;
            _db.SavedChanges -= OnSaved;
            _db.SaveChangesFailed -= OnSaveFailed;
            Detach(entity);
        }
    }

    private static InvalidOperationException NotPersisted() => new(
        "The email OTP change was not written by the DbContext. Check for SaveChanges overrides or interceptors " +
        "that suppress saving or remove entries from the change tracker.");

    /// <summary>Whether two slots are the same one: ordinal, whatever the database's collation says.</summary>
    private static bool IsSameSlot(string email, string purpose, string otherEmail, string otherPurpose)
        => string.Equals(email, otherEmail, StringComparison.Ordinal)
           && string.Equals(purpose, otherPurpose, StringComparison.Ordinal);

    /// <summary>
    /// Whether a verify/invalidate step that lost a deadlock may simply run again. Not inside a transaction (a
    /// caller's one is refused before this point; the guard stays): the server rolled that back as a whole, so only
    /// its owner could restart it. Not after a retrying execution strategy has already given up either.
    /// </summary>
    private bool CanRetryDeadlock(Exception ex)
        => ex is not RetryLimitExceededException
           && IsDeadlock(ex)
           && _db.Database.CurrentTransaction is null
           && System.Transactions.Transaction.Current is null;

    // Error classification. Other constraint/data errors are deliberately not matched, so they propagate instead
    // of being retried. SQLSTATE is standard ADO.NET; SQL Server and SQLite do not set it, and their error numbers
    // are read by reflection to avoid a hard dependency on either driver.

    private static bool IsUniqueViolation(Exception ex)
        => AnyDbException(ex, e => e.SqlState == "23505" // PostgreSQL unique_violation
            || SqlServerNumber(e) is 2601 or 2627
            || SqliteCode(e, "SqliteExtendedErrorCode") is 2067 or 1555); // SQLITE_CONSTRAINT_UNIQUE / _PRIMARYKEY

    /// <summary>The server chose this work as a deadlock (or serialization) victim and rolled it back.</summary>
    private static bool IsDeadlock(Exception ex)
        => AnyDbException(ex, e => e.SqlState is "40P01" or "40001" // deadlock_detected / serialization_failure
            || SqlServerNumber(e) is 1205);

    private static bool IsSqliteBusy(Exception ex)
        => AnyDbException(ex, e => SqliteCode(e, "SqliteErrorCode") is 5 or 6); // SQLITE_BUSY / SQLITE_LOCKED

    /// <summary>Walks the chain: EF and reflection wrap the provider's exception, some strategies twice.</summary>
    private static bool AnyDbException(Exception ex, Func<DbException, bool> predicate)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is DbException db && predicate(db))
                return true;
        return false;
    }

    private static int? SqlServerNumber(DbException ex)
        => ex.GetType().FullName is "Microsoft.Data.SqlClient.SqlException" or "System.Data.SqlClient.SqlException"
            ? ex.GetType().GetProperty("Number")?.GetValue(ex) as int?
            : null;

    private static int? SqliteCode(DbException ex, string property)
        => ex.GetType().FullName == "Microsoft.Data.Sqlite.SqliteException"
            ? ex.GetType().GetProperty(property)?.GetValue(ex) as int?
            : null;

    private static EmailOtpChallengeStatus MapStatus(EmailOtpStoreInvalidationReason reason) => reason switch
    {
        EmailOtpStoreInvalidationReason.Expired => EmailOtpChallengeStatus.Expired,
        EmailOtpStoreInvalidationReason.DeliveryFailed => EmailOtpChallengeStatus.DeliveryFailed,
        EmailOtpStoreInvalidationReason.Manual => EmailOtpChallengeStatus.Revoked,
        _ => EmailOtpChallengeStatus.Superseded,
    };

    private static byte[] NewToken() => Guid.NewGuid().ToByteArray();

    private void Detach(EmailOtpChallenge? entity)
    {
        if (entity is not null)
            _db.Entry(entity).State = EntityState.Detached;
    }
}
