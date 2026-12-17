using FluentValidation;
using Wasla.Application.Abstractions.Notifications;
using Wasla.Application.Notifications;

namespace Wasla.Application.Notifications;

public sealed class UpdateNotificationSettingsCommandValidator : AbstractValidator<UpdateNotificationSettingsCommand>
{
    public UpdateNotificationSettingsCommandValidator()
    {
        RuleFor(x => x.NewOrderSoundName)
            .NotEmpty().WithMessage("Notification.Validation.SoundRequired")
            .Must(v => NotificationSoundOptions.AllowedNames.Contains(v)).WithMessage("Notification.Validation.SoundInvalid");

        RuleFor(x => x.NewOrderSoundRepeatCount)
            .InclusiveBetween(1, 3).WithMessage("Notification.Validation.RepeatCountOutOfRange");

        RuleFor(x => x.NewOrderSoundVolume)
            .InclusiveBetween(0m, 1m).WithMessage("Notification.Validation.VolumeOutOfRange");

        RuleFor(x => x.NewOrderHighlightColor)
            .Must(n =>
            {
                var normalized = NotificationHighlightOptions.NormalizeColor(n);
                return NotificationHighlightOptions.Colors.Contains(normalized) || NotificationHighlightOptions.IsHexColor(normalized);
            })
            .WithMessage("Notification.Validation.HighlightColorInvalid");

        RuleFor(x => x.NewOrderHighlightBehavior)
            .Must(n => NotificationHighlightOptions.Behaviors.Contains(NotificationHighlightOptions.NormalizeBehavior(n)))
            .WithMessage("Notification.Validation.HighlightBehaviorInvalid");

        RuleFor(x => x.NewOrderHighlightDurationSeconds)
            .Must(s => NotificationHighlightOptions.DurationsSeconds.Contains(s))
            .WithMessage("Notification.Validation.HighlightDurationInvalid");
    }
}

