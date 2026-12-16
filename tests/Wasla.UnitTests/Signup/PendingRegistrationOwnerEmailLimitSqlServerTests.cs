using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Wasla.Application.Abstractions.Onboarding.PendingRegistrations;
using Wasla.Application.Abstractions.Onboarding.RegistrationDrafts;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Signup;

/// <summary>
/// The per-owner-email limit of three active registrations under concurrency on a real SQL Server (WAS-99). Every caller
/// has its own context and connection pool, as separate Web processes would. A race holds the first submit right after it
/// counted the email's active registrations, with the email's lock taken and its registration not yet inserted, and starts
/// the second submit only then; the test waits until the second submit is blocked by the first one's session, or has
/// finished without waiting, and only then lets the first continue. No step waits for a fixed time.
/// </summary>
public sealed class PendingRegistrationOwnerEmailLimitSqlServerTests : IClassFixture<SqlServerSignupDatabase>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private readonly SqlServerSignupDatabase _db;

    public PendingRegistrationOwnerEmailLimitSqlServerTests(SqlServerSignupDatabase db)
    {
        _db = db;
        // Each test starts with empty rolling send windows: earlier tests' sends are older than a day.
        _db.Clock.Advance(TimeSpan.FromDays(2));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // --- Two submits for one email -------------------------------------------------------------------

    /// <summary>
    /// The email of the two active registrations, and the emails of the two drafts submitted at once. The second and third
    /// cases are spellings the count treats as the same email: by case, and (under the default collation) <c>ß</c> as
    /// <c>ss</c>, which lower-casing in .NET keeps apart.
    /// </summary>
    public static TheoryData<string, string, string> SameEmail => new()
    {
        { "owner.{0}@sentinel.test", "owner.{0}@sentinel.test", "owner.{0}@sentinel.test" },
        { "Owner.{0}@Sentinel.Test", "owner.{0}@SENTINEL.test", "OWNER.{0}@sentinel.TEST" },
        { "strasse.{0}@sentinel.test", "straße.{0}@sentinel.test", "STRASSE.{0}@sentinel.test" }
    };

    [Theory]
    [MemberData(nameof(SameEmail))]
    public async Task TwoSubmitsForAnEmailWithTwoActiveRegistrations_CreateOne_AndRefuseTheOther(
        string seededTemplate,
        string firstTemplate,
        string secondTemplate)
    {
        var token = SentinelApplicant.NewToken();
        var seeded = Email(seededTemplate, token);
        await SeedAsync(seeded, PendingRegistrationStatus.AwaitingPayment);
        await SeedAsync(seeded, PendingRegistrationStatus.PaymentSucceeded);
        // Not active: an unpaid registration past its expiry, whatever its status says, and a cancelled one.
        await SeedAsync(seeded, PendingRegistrationStatus.AwaitingPayment, expired: true);
        await SeedAsync(seeded, PendingRegistrationStatus.Cancelled);
        await AssertActiveAsync(seeded, 2);
        var first = await DraftAsync(Email(firstTemplate, token));
        var second = await DraftAsync(Email(secondTemplate, token));

        var (firstResult, secondResult, secondWaitedOn) = await RaceAsync(first.Id, second.Id);

        Assert.True(firstResult.Succeeded, firstResult.ErrorCode);
        Assert.False(firstResult.AlreadySubmitted);
        Assert.False(secondResult.Succeeded);
        Assert.Equal(SignupErrorCodes.TooManyAttempts, secondResult.ErrorCode);
        Assert.Equal(1, await RegistrationsAsync(first.Slug, second.Slug));
        await AssertActiveAsync(seeded, 3);
        await AssertNotSubmittedAsync(second.Id);
        // The second submit waited for the first one's owner email lock: the two really overlapped.
        Assert.StartsWith("APPLICATION", secondWaitedOn, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubmitsForDifferentEmails_DoNotWaitForEachOther_AndEachEmailKeepsItsOwnLimit()
    {
        var mine = Email("owner.{0}@sentinel.test", SentinelApplicant.NewToken());
        var theirs = Email("owner.{0}@sentinel.test", SentinelApplicant.NewToken());
        await using (var setup = _db.Open("Setup"))
        {
            var myLocks = await PendingRegistrationOwnerEmailLock.ResourcesAsync(setup, mine, Ct);
            var theirLocks = await PendingRegistrationOwnerEmailLock.ResourcesAsync(setup, theirs, Ct);
            Assert.Empty(myLocks.Intersect(theirLocks));
        }

        foreach (var email in new[] { mine, theirs })
        {
            await SeedAsync(email, PendingRegistrationStatus.AwaitingPayment);
            await SeedAsync(email, PendingRegistrationStatus.AwaitingPayment);
        }

        var first = await DraftAsync(mine);
        var second = await DraftAsync(theirs);

        var (firstResult, secondResult, secondWaitedOn) = await RaceAsync(first.Id, second.Id);

        Assert.Null(secondWaitedOn);
        Assert.True(firstResult.Succeeded, firstResult.ErrorCode);
        Assert.True(secondResult.Succeeded, secondResult.ErrorCode);
        await AssertActiveAsync(mine, 3);
        await AssertActiveAsync(theirs, 3);

        // Each email is now at its own limit.
        var third = await DraftAsync(mine.ToUpperInvariant());
        await using var db = _db.Open("Third");
        var refused = await _db.Drafts(db).SubmitAsync(third.Id, null, Ct);
        Assert.Equal(SignupErrorCodes.TooManyAttempts, refused.ErrorCode);
        await AssertActiveAsync(mine, 3);
    }

    // --- The same draft sent again ------------------------------------------------------------------

    [Fact]
    public async Task TheSameDraftSentAgain_WhileTheFirstHoldsTheEmailLock_AndLater_AnswersWithTheOneRegistration()
    {
        var email = Email("owner.{0}@sentinel.test", SentinelApplicant.NewToken());
        await SeedAsync(email, PendingRegistrationStatus.AwaitingPayment);
        await SeedAsync(email, PendingRegistrationStatus.AwaitingPayment);
        var draft = await DraftAsync(email);

        var (firstResult, againResult, againWaitedOn) = await RaceAsync(draft.Id, draft.Id);

        Assert.True(firstResult.Succeeded, firstResult.ErrorCode);
        Assert.False(firstResult.AlreadySubmitted);
        Assert.True(againResult.Succeeded, againResult.ErrorCode);
        Assert.True(againResult.AlreadySubmitted);
        Assert.Equal(firstResult.RegistrationId, againResult.RegistrationId);
        // The second send waited for the draft row the first one had claimed.
        Assert.StartsWith("KEY", againWaitedOn, StringComparison.Ordinal);

        // Sent once more after the email reached its limit: still the same registration, not the limit's answer.
        await using var db = _db.Open("Later");
        var later = await _db.Drafts(db).SubmitAsync(draft.Id, null, Ct);
        Assert.True(later.Succeeded, later.ErrorCode);
        Assert.True(later.AlreadySubmitted);
        Assert.Equal(firstResult.RegistrationId, later.RegistrationId);
        Assert.Equal(1, await RegistrationsAsync(draft.Slug));
        await AssertActiveAsync(email, 3);
    }

    // --- No lock, no write --------------------------------------------------------------------------

    [Fact]
    public async Task ASubmitThatCannotGetTheEmailLock_WritesNothing_AndCanBeSubmittedAgain()
    {
        var email = Email("owner.{0}@sentinel.test", SentinelApplicant.NewToken());
        var draft = await DraftAsync(email);
        var busy = TimeSpan.FromMilliseconds(200);

        await using (await HoldEmailLockAsync(email.ToUpperInvariant()))
        {
            // The registration service says why: another submit for the email held the lock.
            await using (var db = _db.Open("Service"))
            {
                var stored = await db.RegistrationDrafts.AsNoTracking().SingleAsync(d => d.Id == draft.Id, Ct);
                await using var transaction = await db.Database.BeginTransactionAsync(Ct);
                var created = await _db.Registrations(db, ownerEmailLockTimeout: busy).CreateAsync(
                    new VerifiedRegistration(
                        RegistrationDraftRecords.Request(stored),
                        stored.PasswordHash!,
                        stored.OwnerMobilePhone!,
                        stored.PhoneVerifiedAtUtc!.Value),
                    Ct);
                Assert.False(created.Success);
                Assert.Equal(PendingRegistrationError.OwnerEmailBusy, created.Error);
            }

            // The submit answers with the existing "could not be created, try again" error and leaves the draft as it was.
            await using (var db = _db.Open("Submit"))
            {
                var result = await _db.Drafts(db, ownerEmailLockTimeout: busy).SubmitAsync(draft.Id, null, Ct);
                Assert.False(result.Succeeded);
                Assert.Equal(SignupErrorCodes.RegistrationFailed, result.ErrorCode);
            }

            Assert.Equal(0, await RegistrationsAsync(draft.Slug));
            await AssertNotSubmittedAsync(draft.Id);
        }

        await using var again = _db.Open("Again");
        var retried = await _db.Drafts(again).SubmitAsync(draft.Id, null, Ct);
        Assert.True(retried.Succeeded, retried.ErrorCode);
        Assert.Equal(1, await RegistrationsAsync(draft.Slug));
    }

    [Fact]
    public async Task ASubmitCancelledWhileWaitingForTheEmailLock_WritesNothing_AndCanBeSubmittedAgain()
    {
        var email = Email("owner.{0}@sentinel.test", SentinelApplicant.NewToken());
        var draft = await DraftAsync(email);

        await using (var holder = await HoldEmailLockAsync(email))
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            await using var db = _db.Open("Cancelled");
            // A wait limit far beyond the test, so only the cancellation can end the wait.
            var submit = Task.Run(() => _db.Drafts(db, ownerEmailLockTimeout: Deadline).SubmitAsync(draft.Id, null, request.Token), Ct);
            Assert.StartsWith("APPLICATION", await BlockedByOrFinishedAsync(holder.Session, submit), StringComparison.Ordinal);

            await request.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => submit.WaitAsync(Deadline, Ct));
            Assert.Equal(0, await RegistrationsAsync(draft.Slug));
            await AssertNotSubmittedAsync(draft.Id);
        }

        await using var again = _db.Open("Again");
        var retried = await _db.Drafts(again).SubmitAsync(draft.Id, null, Ct);
        Assert.True(retried.Succeeded, retried.ErrorCode);
        Assert.Equal(1, await RegistrationsAsync(draft.Slug));
    }

    // --- The lock follows the count -----------------------------------------------------------------

    /// <summary>Pairs of owner emails: some the count treats as one email under some collation, some it does not.</summary>
    private static readonly (string A, string B)[] EmailPairs =
    [
        ("owner.{0}@sentinel.test", "OWNER.{0}@SENTINEL.TEST"),
        ("Owner.{0}@Sentinel.Test", "owner.{0}@sentinel.test"),
        ("straße.{0}@sentinel.test", "strasse.{0}@sentinel.test"),
        ("ｏwner.{0}@sentinel.test", "owner.{0}@sentinel.test"),
        ("İnfo.{0}@sentinel.test", "info.{0}@sentinel.test"),
        ("ınfo.{0}@sentinel.test", "INFO.{0}@sentinel.test"),
        ("owner-{0}@sentinel.test", "owner{0}@sentinel.test"),
        ("owner.{0}@sentinel.test", "owner2.{0}@sentinel.test")
    ];

    [Fact]
    public async Task EveryPairOfEmailsTheCountTreatsAsOne_SharesALock_OnThisServersCollation()
    {
        var counted = new List<(string Stored, string Asked)>();
        var apart = new List<(string Stored, string Asked)>();
        await using var db = _db.Open("Inspector");
        var oneActive = _db.Registrations(db, new TenantOnboardingOptions { MaxActivePendingRegistrationsPerOwnerEmail = 1 });

        foreach (var (a, b) in EmailPairs)
        {
            foreach (var (storedTemplate, askedTemplate) in new[] { (a, b), (b, a) })
            {
                var token = SentinelApplicant.NewToken();
                var stored = Email(storedTemplate, token);
                var asked = Email(askedTemplate, token);
                await SeedAsync(stored, PendingRegistrationStatus.AwaitingPayment);

                // The production count: does a registration stored for one email count for the other?
                if (!await oneActive.HasMaximumActiveRegistrationsAsync(asked, Ct))
                {
                    apart.Add((stored, asked));
                    continue;
                }

                counted.Add((stored, asked));
                var storedLocks = await PendingRegistrationOwnerEmailLock.ResourcesAsync(db, stored, Ct);
                var askedLocks = await PendingRegistrationOwnerEmailLock.ResourcesAsync(db, asked, Ct);
                Assert.True(
                    storedLocks.Intersect(askedLocks).Any(),
                    $"The count treats '{storedTemplate}' and '{askedTemplate}' as one email, but they share no lock.");
            }
        }

        // The pairs mean something here: case is ignored, distinct addresses stay apart, and the server's collation equates
        // at least one pair whose .NET lower-cased forms differ, which a hash computed in .NET would have put on two locks.
        Assert.Contains(counted, p => p.Stored.StartsWith("owner.", StringComparison.Ordinal) && p.Asked.StartsWith("OWNER.", StringComparison.Ordinal));
        Assert.Contains(apart, p => p.Asked.StartsWith("owner2.", StringComparison.Ordinal));
        Assert.Contains(counted, p => !string.Equals(
            PendingRegistrationService.CountedOwnerEmail(p.Stored),
            PendingRegistrationService.CountedOwnerEmail(p.Asked),
            StringComparison.Ordinal));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private sealed record Draft(Guid Id, string Slug);

    private static string Email(string template, string token) => string.Format(CultureInfo.InvariantCulture, template, token);

    private async Task<Draft> DraftAsync(string ownerEmail)
    {
        var slug = $"lim{SentinelApplicant.NewToken()}".ToLowerInvariant();
        var id = await _db.VerifiedDraftAsync(SqlServerSignupDatabase.NewMobileE164(), slug, ownerEmail);
        return new Draft(id, slug);
    }

    private async Task SeedAsync(string ownerEmail, PendingRegistrationStatus status, bool expired = false)
    {
        var registration = new SentinelApplicant(status).Entity;
        registration.OwnerEmail = ownerEmail;
        if (expired)
            registration.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
        await using var db = _db.Open("Setup");
        db.PendingRegistrations.Add(registration);
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Exactly <paramref name="expected"/> active registrations for the email, as the production count reads them.</summary>
    private async Task AssertActiveAsync(string ownerEmail, int expected)
    {
        await using var db = _db.Open("Inspector");
        var atExpected = _db.Registrations(db, new TenantOnboardingOptions { MaxActivePendingRegistrationsPerOwnerEmail = expected });
        var aboveExpected = _db.Registrations(db, new TenantOnboardingOptions { MaxActivePendingRegistrationsPerOwnerEmail = expected + 1 });
        Assert.True(await atExpected.HasMaximumActiveRegistrationsAsync(ownerEmail, Ct), $"Fewer than {expected} active registrations.");
        Assert.False(await aboveExpected.HasMaximumActiveRegistrationsAsync(ownerEmail, Ct), $"More than {expected} active registrations.");
    }

    private async Task<int> RegistrationsAsync(params string[] slugs)
    {
        await using var db = _db.Open("Inspector");
        return await db.PendingRegistrations.CountAsync(r => slugs.Contains(r.Slug), Ct);
    }

    /// <summary>The draft is unclaimed, unlinked and still holds its details, so it can be submitted again.</summary>
    private async Task AssertNotSubmittedAsync(Guid draftId)
    {
        await using var db = _db.Open("Inspector");
        var draft = await db.RegistrationDrafts.AsNoTracking().SingleAsync(d => d.Id == draftId, Ct);
        Assert.Null(draft.SubmittedAtUtc);
        Assert.Null(draft.PendingRegistrationId);
        Assert.NotNull(draft.OwnerEmail);
    }

    /// <summary>
    /// Submits <paramref name="firstDraft"/> and holds it right after it counted the owner email's active registrations,
    /// then submits <paramref name="secondDraft"/> from another pool, waits until the second is blocked by the first one's
    /// session or has finished, and lets the first continue. Returns both answers and what the second waited on (null when
    /// it finished without waiting).
    /// </summary>
    private async Task<(RegistrationDraftSubmitResult First, RegistrationDraftSubmitResult Second, string? SecondWaitedOn)> RaceAsync(
        Guid firstDraft,
        Guid secondDraft)
    {
        var pause = CommandPause.After(IsActiveRegistrationCount);
        await using var firstDb = _db.Open("FirstSubmit", pause);
        await using var secondDb = _db.Open("SecondSubmit");
        var firstSession = await SessionIdAsync(firstDb);

        var first = Task.Run(() => _db.Drafts(firstDb).SubmitAsync(firstDraft, null, Ct), Ct);
        try
        {
            await pause.Reached.WaitAsync(Deadline, Ct);
            var second = Task.Run(() => _db.Drafts(secondDb).SubmitAsync(secondDraft, null, Ct), Ct);
            var waitedOn = await BlockedByOrFinishedAsync(firstSession, second);

            pause.Resume();
            return (await first.WaitAsync(Deadline, Ct), await second.WaitAsync(Deadline, Ct), waitedOn);
        }
        finally
        {
            pause.Resume();
        }
    }

    /// <summary>The submit's count of the owner email's active registrations.</summary>
    private static bool IsActiveRegistrationCount(DbCommand command) =>
        command.Transaction is not null
        && command.CommandText.Contains("COUNT(", StringComparison.Ordinal)
        && command.CommandText.Contains("[PendingRegistrations]", StringComparison.Ordinal)
        && command.CommandText.Contains("[OwnerEmail]", StringComparison.Ordinal);

    /// <summary>The session id of the context's own connection, which stays open for the test.</summary>
    private static async Task<int> SessionIdAsync(CentralDbContext db)
    {
        await db.Database.OpenConnectionAsync(Ct);
        return await db.Database.SqlQueryRaw<int>("SELECT CAST(@@SPID AS int) AS [Value]").SingleAsync(Ct);
    }

    /// <summary>
    /// Waits until SQL Server reports a request blocked by <paramref name="session"/> and returns the resource it waits on
    /// (<c>APPLICATION: …</c> for an application lock, <c>KEY: …</c> for a row), or returns null once
    /// <paramref name="caller"/> has finished without being seen blocked.
    /// </summary>
    private async Task<string?> BlockedByOrFinishedAsync(int session, Task caller)
    {
        await using var inspector = _db.Open("Inspector");
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            if (caller.IsCompleted)
                return null;
            var waitResource = await inspector.Database
                .SqlQuery<string>($"SELECT TOP (1) wait_resource AS [Value] FROM sys.dm_exec_requests WHERE blocking_session_id = {session}")
                .ToListAsync(Ct);
            if (waitResource.Count > 0)
                return waitResource[0];
            await Task.Delay(25, Ct);
        }

        Assert.Fail("The second caller was neither blocked by the first one's session nor finished.");
        return null;
    }

    /// <summary>Holds the owner email's lock in a transaction of its own until disposed, as another submit would.</summary>
    private async Task<EmailLockHolder> HoldEmailLockAsync(string ownerEmail)
    {
        var db = _db.Open("Holder");
        var session = await SessionIdAsync(db);
        var transaction = await db.Database.BeginTransactionAsync(Ct);
        Assert.Equal(
            CentralLockOutcome.Granted,
            await PendingRegistrationOwnerEmailLock.AcquireAsync(db, ownerEmail, TimeSpan.FromSeconds(10), Ct));
        return new EmailLockHolder(db, transaction, session);
    }

    private sealed class EmailLockHolder(CentralDbContext db, IDbContextTransaction transaction, int session) : IAsyncDisposable
    {
        public int Session { get; } = session;

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await db.DisposeAsync();
        }
    }
}
