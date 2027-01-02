using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Application.Abstractions.Onboarding.RegistrationDrafts;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Plans;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sms;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Signup;

/// <summary>
/// Free pilot invitations over a file-backed SQLite CentralDb and SQLite tenant databases: creating one with a fixed
/// address and prefill, refusing an address in use, opening the link (unknown, malformed, expired, used, not prepared),
/// renewing it, and completing the form, which activates the first owner account without a payment record, an SMS or a
/// phone proof. All values are fake. SQLite serializes writers, so the concurrent completion here shows the claim logic,
/// not SQL Server locking.
/// </summary>
public sealed class PilotInvitationServiceTests : IDisposable
{
    private const int CityId = 54;
    private const int DistrictId = 5401;
    private const int NeighborhoodId = 540101;
    private const string OwnerPassword = "Fake-pilot-pass-1";
    private static readonly DateTime Now = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly SignupTestClock _clock = new(Now);
    private readonly FakeSmsOutbox _outbox = new();

    public PilotInvitationServiceTests()
    {
        using var db = _central.CreateContext();
        db.Cities.Add(new City { Id = CityId, CountryCode = "TR", Name = "Sakarya", IsActive = true });
        db.Districts.Add(new District { Id = DistrictId, CityId = CityId, Name = "Akyazı", IsActive = true });
        db.Neighborhoods.Add(new Neighborhood { Id = NeighborhoodId, DistrictId = DistrictId, Name = "İnönü", IsActive = true });
        db.SaveChanges();
    }

    public void Dispose()
    {
        _tenants.Dispose();
        _central.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // --- Create -------------------------------------------------------------------------------------

    [Fact]
    public async Task Create_StoresTheFixedAddressAndPrefill_AndOnlyTheTokenHash()
    {
        var result = await CreateAsync();

        Assert.True(result.Succeeded, result.Message);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", result.Token);
        Assert.Equal("hardal-burger.app.wasla.local", result.PrimaryDomain);
        Assert.Equal(Now.AddDays(7), result.ExpiresAtUtc);

        await using var db = _central.CreateContext();
        var registration = await db.PendingRegistrations.SingleAsync(Ct);
        Assert.Equal(PendingRegistrationStatus.PilotInvited, registration.Status);
        Assert.Equal("hardal-burger", registration.Slug);
        Assert.Equal("hardal-burger.app.wasla.local", registration.PrimaryDomain);
        Assert.Equal("Hardal Burger", registration.BusinessName);
        Assert.Equal("Sedat Can ÖZSOY", registration.OwnerFullName);
        Assert.Equal((CityId, DistrictId, NeighborhoodId), (registration.CityId!.Value, registration.DistrictId!.Value, registration.NeighborhoodId!.Value));
        Assert.Equal(("Sakarya", "Akyazı", "İnönü"), (registration.City, registration.District, registration.Neighborhood));
        Assert.Equal(("Ada Caddesi", "54400"), (registration.StreetAddress, registration.PostalCode));
        Assert.Equal(string.Empty, registration.PasswordHash);
        Assert.Equal(string.Empty, registration.OwnerEmail);
        Assert.Null(registration.OwnerPhoneVerifiedAtUtc);

        var invitation = await db.PilotInvitations.SingleAsync(Ct);
        Assert.Equal(registration.Id, invitation.PendingRegistrationId);
        Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes(result.Token!)), invitation.TokenHash);
        Assert.Null(invitation.CompletedAtUtc);
        Assert.Empty(await db.BillingSubscriptions.ToListAsync(Ct));
        Assert.Empty(await db.BillingPayments.ToListAsync(Ct));
    }

    [Fact]
    public async Task Create_StopsWhenATenantUsesTheAddress_AndWritesNothing()
    {
        _central.AddTenant("hardal-burger");

        var result = await CreateAsync();

        Assert.Equal(PilotInvitationCreateOutcome.SlugUnavailable, result.Outcome);
        Assert.Null(result.Token);
        await using var db = _central.CreateContext();
        Assert.Empty(await db.PendingRegistrations.ToListAsync(Ct));
        Assert.Empty(await db.PilotInvitations.ToListAsync(Ct));
    }

    [Fact]
    public async Task Create_StopsWhenAnotherInvitationHoldsTheAddress_EvenAfterItExpired()
    {
        Assert.True((await CreateAsync()).Succeeded);
        _clock.Advance(TimeSpan.FromDays(30));

        var second = await CreateAsync();

        Assert.Equal(PilotInvitationCreateOutcome.SlugUnavailable, second.Outcome);
        await using var db = _central.CreateContext();
        Assert.Single(await db.PilotInvitations.ToListAsync(Ct));
    }

    [Theory]
    [InlineData("admin", "Starter", "Sakarya")]
    [InlineData("mail", "Starter", "Sakarya")]
    [InlineData("Hardal Burger!", "Starter", "Sakarya")]
    [InlineData("hardal-burger", "Enterprise", "Sakarya")]
    [InlineData("hardal-burger", "Gold", "Sakarya")]
    [InlineData("hardal-burger", "Starter", "Atlantis")]
    public async Task Create_RefusesInvalidInput_AndWritesNothing(string slug, string plan, string city)
    {
        var result = await CreateAsync(Request() with { Slug = slug, PlanCode = plan, City = city });

        Assert.Equal(PilotInvitationCreateOutcome.Invalid, result.Outcome);
        await using var db = _central.CreateContext();
        Assert.Empty(await db.PendingRegistrations.ToListAsync(Ct));
    }

    // --- Open ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Open_AMalformedOrUnknownToken_IsInvalid(string? token)
    {
        await PrepareAsync(await CreateAsync());

        var opened = await Service().OpenAsync(token, null, Ct);

        Assert.Equal(PilotInvitationOpenOutcome.Invalid, opened.Outcome);
        Assert.Null(opened.DraftId);
    }

    [Fact]
    public async Task Open_BeforeThePanelIsPrepared_IsNotReady()
    {
        var created = await CreateAsync();

        var opened = await Service().OpenAsync(created.Token, null, Ct);

        Assert.Equal(PilotInvitationOpenOutcome.NotReady, opened.Outcome);
    }

    [Fact]
    public async Task Open_APreparedInvitation_StartsAPrefilledDraft_AndDoesNotUseTheInvitation()
    {
        var created = await CreateAsync();
        await PrepareAsync(created);

        var opened = await Service().OpenAsync(created.Token, null, Ct);
        var again = await Service().OpenAsync(created.Token, opened.DraftId, Ct);

        Assert.Equal(PilotInvitationOpenOutcome.Opened, opened.Outcome);
        Assert.Equal(opened.DraftId, again.DraftId);
        var view = await Drafts().GetAsync(opened.DraftId!.Value, Ct);
        Assert.NotNull(view!.Pilot);
        Assert.Equal("hardal-burger", view.Pilot.Slug);
        Assert.Null(view.Restaurant);
        Assert.Equal("Hardal Burger", view.Pilot.RestaurantPrefill!.BusinessName);
        Assert.Equal((CityId, DistrictId), (view.Pilot.RestaurantPrefill.CityId, view.Pilot.RestaurantPrefill.DistrictId));
        Assert.Equal("Sedat Can ÖZSOY", view.Pilot.OwnerFullNamePrefill);
        await using var db = _central.CreateContext();
        Assert.Null((await db.PilotInvitations.SingleAsync(Ct)).CompletedAtUtc);
    }

    [Fact]
    public async Task Open_AfterTheValidity_IsExpired()
    {
        var created = await CreateAsync();
        await PrepareAsync(created);
        _clock.Advance(TimeSpan.FromDays(7));

        Assert.Equal(PilotInvitationOpenOutcome.Expired, (await Service().OpenAsync(created.Token, null, Ct)).Outcome);
    }

    // --- Renew --------------------------------------------------------------------------------------

    [Fact]
    public async Task Renew_ReplacesTheLink_AndTheOldLinkAndItsFormsStopWorking()
    {
        var created = await CreateAsync();
        await PrepareAsync(created);
        var oldDraft = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        _clock.Advance(TimeSpan.FromDays(8));

        var renewed = await Service().RenewAsync(created.RegistrationId!.Value, TimeSpan.FromDays(3), Ct);

        Assert.True(renewed.Succeeded, renewed.Message);
        Assert.NotEqual(created.Token, renewed.Token);
        Assert.Equal(PilotInvitationOpenOutcome.Invalid, (await Service().OpenAsync(created.Token, null, Ct)).Outcome);
        Assert.Null(await Drafts().GetAsync(oldDraft, Ct));
        Assert.Equal(PilotInvitationOpenOutcome.Opened, (await Service().OpenAsync(renewed.Token, null, Ct)).Outcome);
    }

    [Fact]
    public async Task Renew_RefusesACompletedInvitation()
    {
        var created = await CreateAsync();
        await PrepareAsync(created);
        Assert.True((await CompleteFormAsync(created.Token!)).Succeeded);

        var renewed = await Service().RenewAsync(created.RegistrationId!.Value, TimeSpan.FromDays(3), Ct);

        Assert.Equal(PilotInvitationCreateOutcome.AlreadyCompleted, renewed.Outcome);
        Assert.Null(renewed.Token);
    }

    // --- Complete -----------------------------------------------------------------------------------

    [Fact]
    public async Task Complete_ActivatesTheFirstOwner_WithTheSubmittedValues_AndNoPaymentOrSms()
    {
        var created = await CreateAsync();
        var tenantId = await PrepareAsync(created);

        var submitted = await CompleteFormAsync(created.Token!, businessName: "Hardal Burger Akyazı", slugInRequest: "someone-else");

        Assert.True(submitted.Succeeded, submitted.ErrorCode);
        var signIn = submitted.PilotSignIn!;
        Assert.Equal((tenantId, "hardal-burger.app.wasla.local", "owner@hardal.test"), (signIn.TenantId, signIn.PrimaryDomain, signIn.Email));

        await using var tenantDb = await _tenants.CreateAsync(tenantId, Ct);
        var owner = await tenantDb.AppUsers.SingleAsync(Ct);
        Assert.Equal((signIn.UserId, UserRole.Owner, true), (owner.Id, owner.Role, owner.IsActive));
        Assert.True(BCrypt.Net.BCrypt.Verify(OwnerPassword, owner.PasswordHash));

        await using var db = _central.CreateContext();
        var registration = await db.PendingRegistrations.SingleAsync(Ct);
        Assert.Equal(PendingRegistrationStatus.Provisioned, registration.Status);
        Assert.Equal("hardal-burger", registration.Slug);
        Assert.Equal("Hardal Burger Akyazı", registration.BusinessName);
        Assert.Equal("owner@hardal.test", registration.OwnerEmail);
        Assert.Equal("+905321234567", registration.OwnerPhone);
        Assert.Null(registration.OwnerPhoneVerifiedAtUtc);
        Assert.Equal("Hardal Burger Akyazı", (await db.Tenants.SingleAsync(t => t.Id == tenantId, Ct)).Name);
        var invitation = await db.PilotInvitations.SingleAsync(Ct);
        Assert.Equal((Now, signIn.UserId), (invitation.CompletedAtUtc!.Value, invitation.OwnerUserId!.Value));
        Assert.Empty(await db.BillingSubscriptions.ToListAsync(Ct));
        Assert.Empty(await db.BillingPayments.ToListAsync(Ct));
        Assert.Null(registration.SimulatedPaymentReference);
        Assert.Null(registration.PaymentSucceededAtUtc);
        Assert.Empty(await db.RegistrationPhoneVerificationSends.ToListAsync(Ct));
    }

    /// <summary>
    /// The owner gets one panel ready email, for what they submitted, once their account exists: not while the operator
    /// prepares the panel, not for a repeated submit, and not for another form of the used invitation.
    /// </summary>
    [Fact]
    public async Task Complete_SendsThePanelReadyEmail_Once_WithTheSubmittedValues()
    {
        var created = await CreateAsync();
        await PrepareAsync(created);
        var first = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        var second = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        await SaveSectionsAsync(first, businessName: "Deneme Burger", email: "ayse@example.test");
        await SaveSectionsAsync(second, email: "other@example.test");
        var emails = new RecordingEmails();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        Assert.True((await Drafts(emails: emails).SubmitAsync(first, EmailLanguage.English, request.Token)).Succeeded);
        Assert.True((await Drafts(emails: emails).SubmitAsync(first, EmailLanguage.English, request.Token)).AlreadySubmitted);
        Assert.Equal(SignupErrorCodes.InvitationUsed, (await Drafts(emails: emails).SubmitAsync(second, null, request.Token)).ErrorCode);

        var (email, token) = Assert.Single(emails.Sent);
        Assert.Equal(("ayse@example.test", "Your Wasla business panel is ready"), (email.ToEmail, email.Subject));
        Assert.Contains("Deneme Burger", email.TextBody, StringComparison.Ordinal);
        await using var db = _central.CreateContext();
        var registration = await db.PendingRegistrations.SingleAsync(r => r.Id == created.RegistrationId, Ct);
        Assert.Contains($"https://{registration.PrimaryDomain}/auth/login", email.TextBody, StringComparison.Ordinal);
        // Its own time limit: closing the page after the form is saved does not stop it, a server that hangs does.
        Assert.True(token.CanBeCanceled);
        Assert.NotEqual(request.Token, token);
    }

    [Fact]
    public async Task Complete_AnEmailThatFails_DoesNotFailTheForm()
    {
        var created = await CreateAsync();
        var tenantId = await PrepareAsync(created);
        var draftId = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        await SaveSectionsAsync(draftId);
        var emails = new RecordingEmails { Failure = new InvalidOperationException("The mail server refused.") };

        var submitted = await Drafts(emails: emails).SubmitAsync(draftId, null, Ct);

        Assert.True(submitted.Succeeded, submitted.ErrorCode);
        Assert.NotNull(submitted.PilotSignIn);
        Assert.Single(emails.Sent);
        await using var db = _central.CreateContext();
        Assert.NotNull((await db.PilotInvitations.SingleAsync(Ct)).CompletedAtUtc);
        await using var tenantDb = await _tenants.CreateAsync(tenantId, Ct);
        Assert.Single(await tenantDb.AppUsers.ToListAsync(Ct));
    }

    private sealed class RecordingEmails : IEmailSender
    {
        public List<(EmailMessage Email, CancellationToken Token)> Sent { get; } = [];

        public Exception? Failure { get; init; }

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            Sent.Add((message, ct));
            return Failure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Complete_ARefusedSubmitDoesNotUseTheInvitation()
    {
        var created = await CreateAsync();
        await PrepareAsync(created);
        var draftId = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;

        var early = await Drafts().SubmitAsync(draftId, EmailLanguage.Turkish, Ct);

        Assert.Equal(SignupErrorCodes.DraftIncomplete, early.ErrorCode);
        await using (var db = _central.CreateContext())
            Assert.Null((await db.PilotInvitations.SingleAsync(Ct)).CompletedAtUtc);
        Assert.True((await CompleteFormAsync(created.Token!, draftId)).Succeeded);
    }

    [Fact]
    public async Task Complete_AfterTheValidity_IsExpired_AndActivatesNothing()
    {
        var created = await CreateAsync();
        var tenantId = await PrepareAsync(created);
        var draftId = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        await SaveSectionsAsync(draftId);
        _clock.Advance(TimeSpan.FromHours(2));
        await using (var db = _central.CreateContext())
        {
            var invitation = await db.PilotInvitations.SingleAsync(Ct);
            invitation.ExpiresAtUtc = Now.AddHours(1);
            await db.SaveChangesAsync(Ct);
        }

        var submitted = await Drafts().SubmitAsync(draftId, null, Ct);

        Assert.Equal(SignupErrorCodes.InvitationExpired, submitted.ErrorCode);
        await using var tenantDb = await _tenants.CreateAsync(tenantId, Ct);
        Assert.Empty(await tenantDb.AppUsers.ToListAsync(Ct));
    }

    [Fact]
    public async Task Complete_AUsedInvitation_RefusesASecondForm_AndARepeatedSubmitActivatesNothingNew()
    {
        var created = await CreateAsync();
        var tenantId = await PrepareAsync(created);
        var first = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        var second = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        await SaveSectionsAsync(first);
        await SaveSectionsAsync(second, email: "other@hardal.test");

        var completed = await Drafts().SubmitAsync(first, null, Ct);
        var repeated = await Drafts().SubmitAsync(first, null, Ct);
        var other = await Drafts().SubmitAsync(second, null, Ct);

        Assert.True(completed.Succeeded);
        Assert.True(repeated is { Succeeded: true, AlreadySubmitted: true, PilotSignIn: null });
        Assert.Equal(SignupErrorCodes.InvitationUsed, other.ErrorCode);
        Assert.Equal(PilotInvitationOpenOutcome.Used, (await Service().OpenAsync(created.Token, null, Ct)).Outcome);
        await using var tenantDb = await _tenants.CreateAsync(tenantId, Ct);
        Assert.Equal("owner@hardal.test", (await tenantDb.AppUsers.SingleAsync(Ct)).Email);
    }

    [Fact]
    public async Task Complete_TwoFormsAtTheSameMoment_ActivateOneOwner()
    {
        var created = await CreateAsync();
        var tenantId = await PrepareAsync(created);
        var first = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        var second = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        await SaveSectionsAsync(first, email: "first@hardal.test");
        await SaveSectionsAsync(second, email: "second@hardal.test");

        var results = await Task.WhenAll(
            Task.Run(() => Drafts().SubmitAsync(first, null, Ct), Ct),
            Task.Run(() => Drafts().SubmitAsync(second, null, Ct), Ct));

        Assert.Single(results, r => r.Succeeded);
        Assert.Single(results, r => r.ErrorCode == SignupErrorCodes.InvitationUsed);
        await using var tenantDb = await _tenants.CreateAsync(tenantId, Ct);
        Assert.Single(await tenantDb.AppUsers.ToListAsync(Ct));
    }

    [Theory]
    [InlineData("owner@hardal.test")]
    [InlineData("corrected@hardal.test")]
    public async Task Complete_ACommitThatFailsAfterTheOwnerWasWritten_IsCompletedByTheRetry(string retryEmail)
    {
        var created = await CreateAsync();
        var tenantId = await PrepareAsync(created);
        var draftId = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;
        await SaveSectionsAsync(draftId);

        // The owner account reaches the tenant database; the CentralDb commit then fails.
        var failing = new FailFirstCommit();
        var emails = new RecordingEmails();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Drafts(_central.CreateContextWith(failing), emails).SubmitAsync(draftId, null, Ct));
        Assert.Empty(emails.Sent);
        Assert.True(failing.Failed);
        await using (var db = _central.CreateContext())
            Assert.Null((await db.PilotInvitations.SingleAsync(Ct)).CompletedAtUtc);
        Guid halfWrittenId;
        await using (var tenantDb = await _tenants.CreateAsync(tenantId, Ct))
            halfWrittenId = (await tenantDb.AppUsers.SingleAsync(Ct)).Id;

        if (retryEmail != "owner@hardal.test")
        {
            Assert.True((await Drafts().SaveOwnerAsync(draftId, new RegistrationOwnerInput
            {
                FullName = "Sedat Can Özsoy", Email = retryEmail, MobilePhone = "0532 123 45 67"
            }, Ct)).Succeeded);
        }

        var retried = await Drafts().SubmitAsync(draftId, null, Ct);

        Assert.True(retried.Succeeded, retried.ErrorCode);
        Assert.Equal(halfWrittenId, retried.PilotSignIn!.UserId);
        await using (var tenantDb = await _tenants.CreateAsync(tenantId, Ct))
        {
            var owner = await tenantDb.AppUsers.SingleAsync(Ct);
            Assert.Equal((halfWrittenId, retryEmail), (owner.Id, owner.Email));
        }

        // Once completed, no invitation path changes the activated account.
        var other = (await Service().OpenAsync(created.Token, null, Ct)).Outcome;
        Assert.Equal(PilotInvitationOpenOutcome.Used, other);
    }

    private sealed class FailFirstCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public bool Failed { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (!Failed)
            {
                Failed = true;
                throw new InvalidOperationException("Simulated CentralDb commit failure.");
            }

            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Complete_RefusesATenantThatAlreadyHasAnotherUser()
    {
        var created = await CreateAsync();
        var tenantId = await PrepareAsync(created);
        _tenants.Seed(tenantId, db => db.AppUsers.Add(new Domain.Entities.TenantDb.AppUser
        {
            Email = "existing@hardal.test", PasswordHash = "x", FullName = "Existing", Role = UserRole.Owner
        }));

        var submitted = await CompleteFormAsync(created.Token!);

        Assert.Equal(SignupErrorCodes.InvitationNotReady, submitted.ErrorCode);
        await using var db = _central.CreateContext();
        Assert.Null((await db.PilotInvitations.SingleAsync(Ct)).CompletedAtUtc);
    }

    [Fact]
    public async Task APilotDraft_HasNoPlanStep()
    {
        var created = await CreateAsync();
        await PrepareAsync(created);
        var draftId = (await Service().OpenAsync(created.Token, null, Ct)).DraftId!.Value;

        var saved = await Drafts().SavePlanAsync(draftId, new RegistrationPlanInput("ProPlus", "Yearly"), Ct);

        Assert.Equal(SignupErrorCodes.DraftInvalidRequest, saved.ErrorCode);
        Assert.Equal("Starter", (await Drafts().GetAsync(draftId, Ct))!.Plan!.PlanCode);
    }

    [Fact]
    public async Task APublicDraft_StillNeedsItsPhoneProof_AndCannotTakeTheInvitedAddress()
    {
        var created = await CreateAsync();
        await PrepareAsync(created);
        var drafts = Drafts();
        var plan = await drafts.SavePlanAsync(null, new RegistrationPlanInput("Starter", "Monthly"), Ct);
        var draftId = plan.Draft!.Id;

        var taken = await Drafts().SaveRestaurantAsync(draftId, new RegistrationRestaurantInput(
            "Copy Burger", ["burger"], "Mobile", "5321234567", null, "hardal-burger", "Türkiye",
            CityId, DistrictId, NeighborhoodId, null, null, null, "İnönü", "Ada Caddesi", null, null, null, null, null, null), Ct);
        Assert.Contains(taken.FieldErrors, e => e.Field == "slug" && e.Code == SignupErrorCodes.SlugUnavailable);

        Assert.True((await Drafts().SaveRestaurantAsync(draftId, new RegistrationRestaurantInput(
            "Public Burger", ["burger"], "Mobile", "5321234567", null, "public-burger", "Türkiye",
            CityId, DistrictId, NeighborhoodId, null, null, null, "İnönü", "Ada Caddesi", null, null, null, null, null, null), Ct)).Succeeded);
        Assert.True((await Drafts().SaveOwnerAsync(draftId, new RegistrationOwnerInput
        {
            FullName = "Public Owner", Email = "public@burger.test", MobilePhone = "0532 111 22 33",
            Password = OwnerPassword, ConfirmPassword = OwnerPassword
        }, Ct)).Succeeded);

        var submitted = await Drafts().SubmitAsync(draftId, null, Ct);

        Assert.Equal(SignupErrorCodes.PhoneNotVerified, submitted.ErrorCode);
        Assert.Null(submitted.PilotSignIn);
        await using var db = _central.CreateContext();
        Assert.Single(await db.PendingRegistrations.ToListAsync(Ct));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private static PilotInvitationRequest Request() => new(
        "hardal-burger",
        "Hardal Burger",
        "Sedat Can ÖZSOY",
        "sakarya",
        "AKYAZI",
        "İnönü",
        "Ada Caddesi",
        "54400",
        "Kuzuluk Durağı, 7031. Sk. karşısı",
        "Starter",
        TimeSpan.FromDays(7));

    private async Task<PilotInvitationCreateResult> CreateAsync(PilotInvitationRequest? request = null)
    {
        await using var db = _central.CreateContext();
        return await PilotInvitationTestServices.Invitations(db, _clock).CreateAsync(request ?? Request(), Ct);
    }

    private PilotInvitationService Service() => PilotInvitationTestServices.Invitations(_central.CreateContext(), _clock);

    private RegistrationDraftService Drafts(CentralDbContext? central = null, IEmailSender? emails = null)
    {
        var db = central ?? _central.CreateContext();
        return new RegistrationDraftService(
            db,
            new WaslaPlanCatalog(),
            new SignupReferenceDataService(db),
            new PendingRegistrationService(db, new WaslaPlanCatalog(), new SignupReferenceDataService(db),
                Options.Create(new TenantOnboardingOptions()), NullLogger<PendingRegistrationService>.Instance),
            new FakeSmsSender(_outbox, _clock),
            PilotInvitationTestServices.Completion(db, _clock, _tenants, emails),
            Options.Create(new SignupOptions()),
            new OwnChannel.OwnChannelRelease(),
            _clock,
            NullLogger<RegistrationDraftService>.Instance);
    }

    /// <summary>What provisioning leaves for a pilot: a tenant with its database and membership, and no owner account.</summary>
    private async Task<Guid> PrepareAsync(PilotInvitationCreateResult created)
    {
        var tenant = _central.AddTenant("hardal-burger", name: "Hardal Burger", planCode: "Starter");
        _tenants.CreateTenantDatabase(tenant.Id);
        await using var db = _central.CreateContext();
        var registration = await db.PendingRegistrations.SingleAsync(r => r.Id == created.RegistrationId, Ct);
        registration.Status = PendingRegistrationStatus.Provisioned;
        registration.TenantId = tenant.Id;
        registration.ProvisionedAtUtc = Now;
        await db.SaveChangesAsync(Ct);
        return tenant.Id;
    }

    private async Task SaveSectionsAsync(Guid draftId, string businessName = "Hardal Burger", string slugInRequest = "hardal-burger", string email = "owner@hardal.test")
    {
        var restaurant = await Drafts().SaveRestaurantAsync(draftId, new RegistrationRestaurantInput(
            businessName, ["burger"], "Mobile", "5321234567", null, slugInRequest, "Türkiye",
            CityId, DistrictId, NeighborhoodId, null, null, null, "İnönü", "Ada Caddesi", "12", null, null,
            "Kuzuluk Durağı", "54400", null), Ct);
        Assert.True(restaurant.Succeeded, restaurant.ErrorCode + string.Join(",", restaurant.FieldErrors.Select(e => e.Field + ":" + e.Code)));
        Assert.Equal("hardal-burger", restaurant.Draft!.Restaurant!.Slug);

        var owner = await Drafts().SaveOwnerAsync(draftId, new RegistrationOwnerInput
        {
            FullName = "Sedat Can Özsoy",
            Email = email,
            MobilePhone = "0532 123 45 67",
            Password = OwnerPassword,
            ConfirmPassword = OwnerPassword
        }, Ct);
        Assert.True(owner.Succeeded, owner.ErrorCode + string.Join(",", owner.FieldErrors.Select(e => e.Field + ":" + e.Code)));
    }

    private async Task<RegistrationDraftSubmitResult> CompleteFormAsync(
        string token, Guid? draftId = null, string businessName = "Hardal Burger", string slugInRequest = "hardal-burger")
    {
        var id = draftId ?? (await Service().OpenAsync(token, null, Ct)).DraftId!.Value;
        await SaveSectionsAsync(id, businessName, slugInRequest);
        return await Drafts().SubmitAsync(id, EmailLanguage.Turkish, Ct);
    }
}
