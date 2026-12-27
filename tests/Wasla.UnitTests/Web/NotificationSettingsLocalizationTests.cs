using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Wasla.Application.Abstractions.Notifications;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Notifications;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Models.Notifications;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The notification settings speak the user's language with the real resources: the sound list names each sound in
/// it (the stored names bell1… are identifiers only), and a refused save says why in it, for the controller's own volume check
/// and for the shared validator's rules alike.
/// </summary>
public sealed class NotificationSettingsLocalizationTests
{
    public static TheoryData<string, string, string> SoundNames => new()
    {
        { "tr-TR", "Servis zili", "Bisiklet zili" },
        { "en-US", "Service bell", "Bicycle bell" },
        { "ar-SA", "جرس الخدمة", "جرس الدراجة" },
        { "ru-RU", "Сервисный звонок", "Велосипедный звонок" },
    };

    public static TheoryData<string, string> VolumeMessages => new()
    {
        { "tr-TR", "Ses seviyesi %25, %50, %75 veya %100 olmalıdır." },
        { "en-US", "Volume must be 25%, 50%, 75% or 100%." },
        { "ar-SA", "يجب أن يكون مستوى الصوت 25% أو 50% أو 75% أو 100%." },
        { "ru-RU", "Громкость должна быть 25%, 50%, 75% или 100%." },
    };

    public static TheoryData<string, string> RepeatCountMessages => new()
    {
        { "tr-TR", "Tekrar sayısı 1 ile 3 arasında olmalıdır." },
        { "en-US", "Repeat count must be between 1 and 3." },
        { "ar-SA", "يجب أن يكون عدد التكرار بين 1 و3." },
        { "ru-RU", "Число повторов должно быть от 1 до 3." },
    };

    public static TheoryData<string> Cultures => new() { "tr-TR", "en-US", "ar-SA", "ru-RU" };

    [Theory]
    [MemberData(nameof(SoundNames))]
    public async Task TheSoundList_NamesEachSoundInTheUsersLanguage(string culture, string first, string last)
    {
        using var _ = new CultureScope(culture);
        var controller = CreateController();

        var modal = Assert.IsType<NotificationSettingsViewModel>(
            Assert.IsType<PartialViewResult>(await controller.Get(TestContext.Current.CancellationToken)).Model);
        var current = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(await controller.Current(TestContext.Current.CancellationToken)).Value)
            .GetProperty("availableSounds").EnumerateArray().ToList();

        Assert.Equal(NotificationSoundOptions.AllowedNames, modal.AvailableSounds.Select(s => s.Name));
        Assert.Equal(first, modal.AvailableSounds[0].Label);
        Assert.Equal(last, modal.AvailableSounds[^1].Label);
        Assert.Equal(modal.AvailableSounds.Select(s => s.Label), current.Select(s => s.GetProperty("label").GetString()));
        Assert.Equal(NotificationSoundOptions.AllowedNames.Count, modal.AvailableSounds.Select(s => s.Label).Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(VolumeMessages))]
    public async Task ARefusedVolume_SaysWhyInTheUsersLanguage(string culture, string expected)
    {
        using var _ = new CultureScope(culture);
        var controller = CreateController();

        await controller.Post(new NotificationSettingsViewModel { NewOrderSoundVolumePercent = 30 }, TestContext.Current.CancellationToken);

        var error = Assert.Single(controller.ModelState[nameof(NotificationSettingsViewModel.NewOrderSoundVolumePercent)]!.Errors);
        Assert.Equal(expected, error.ErrorMessage);
    }

    [Theory]
    [MemberData(nameof(RepeatCountMessages))]
    public async Task ARuleOfTheSharedValidator_SaysWhyInTheUsersLanguage(string culture, string expected)
    {
        using var _ = new CultureScope(culture);
        var controller = CreateController();

        await controller.Post(new NotificationSettingsViewModel { NewOrderSoundRepeatCount = 5 }, TestContext.Current.CancellationToken);

        var error = Assert.Single(controller.ModelState[nameof(UpdateNotificationSettingsCommand.NewOrderSoundRepeatCount)]!.Errors);
        Assert.Equal(expected, error.ErrorMessage);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void EveryValidatorRule_HasItsMessageInTheUsersLanguage(string culture)
    {
        using var _ = new CultureScope(culture);
        var everythingWrong = new UpdateNotificationSettingsCommand
        {
            NewOrderSoundName = "",
            NewOrderSoundRepeatCount = 9,
            NewOrderSoundVolume = 2m,
            NewOrderHighlightColor = "not-a-color",
            NewOrderHighlightBehavior = "spin",
            NewOrderHighlightDurationSeconds = 15
        };

        var keys = new UpdateNotificationSettingsCommandValidator().Validate(everythingWrong).Errors
            .Select(e => e.ErrorMessage).Distinct().ToList();

        // Both sound rules, repeat count, volume and highlight duration. The highlight color and behavior rules normalize
        // an unknown value to the default before they check it, so no input makes them refuse.
        Assert.Equal(5, keys.Count);
        Assert.All(keys, key =>
        {
            var text = NotificationSettingsSoundResolutionTests.Localizer[key];
            Assert.False(text.ResourceNotFound, $"{key} has no text in {culture}.");
            Assert.NotEqual(key, text.Value);
        });
    }

    private static NotificationSettingsController CreateController()
    {
        var controller = new NotificationSettingsController(
            new FixedCurrentTenantService(),
            new DefaultNotificationSettingsService(),
            new UpdateNotificationSettingsCommandValidator(),
            new EmptyWebHostEnvironment(),
            NotificationSettingsSoundResolutionTests.Localizer,
            new NotificationSettingsSoundResolutionTests.UnversionedFiles());

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())],
                    authenticationType: "Test"))
            }
        };

        return controller;
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
        private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;

        public CultureScope(string culture)
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        }

        public void Dispose()
        {
            CultureInfo.CurrentCulture = _culture;
            CultureInfo.CurrentUICulture = _uiCulture;
        }
    }

    private sealed class FixedCurrentTenantService : ICurrentTenantService
    {
        public ResolvedTenantDto? CurrentTenant { get; } =
            new(Guid.NewGuid(), "Tenant", "tenant", "tenant.app.wasla.local");
    }

    private sealed class DefaultNotificationSettingsService : IUserNotificationSettingsService
    {
        public Task<GetNotificationSettingsResult> GetAsync(Guid tenantId, Guid userId, CancellationToken ct) =>
            Task.FromResult(new GetNotificationSettingsResult());

        // A refused save never reaches the store.
        public Task UpdateAsync(Guid tenantId, Guid userId, UpdateNotificationSettingsCommand command, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class EmptyWebHostEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Wasla.Web";
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
