using System.Globalization;
using Microsoft.Extensions.Options;

namespace Wasla.Web.Legal;

/// <summary>
/// Whether the legal texts and the contact form's privacy notice may be shown (WAS-314): the terms of use with their
/// annex, the users' privacy notice and the cookie policy are published together. A
/// text is published only when every fact it names is configured and everything it promises is confirmed
/// (<see cref="LegalTextOptions"/>). Until then it is a draft, which only the <c>Development</c> environment shows, with
/// its blanks marked; everywhere else its page answers 404, and signup asks for no acceptance, as before the texts existed.
/// </summary>
/// <remarks>
/// Built from the options where it is needed rather than registered, so every host that renders a page with a link to the
/// texts works without a registration of its own; without the section nothing is published.
/// </remarks>
public sealed class LegalTexts
{
    /// <summary>
    /// The version of the terms of use with their annex, stored with every acceptance. Raise it with every change of the
    /// Turkish text that changes its meaning; <c>LegalTextsTests</c> fails when the text changes without it.
    /// </summary>
    public const string TermsVersion = "1";

    /// <summary>The version of the users' privacy notice, under the same rule.</summary>
    public const string UserNoticeVersion = "1";

    /// <summary>The version of the cookie policy, under the same rule. Nobody accepts it, so it is not stored.</summary>
    public const string CookiePolicyVersion = "1";

    private readonly bool _development;

    public LegalTexts(IOptions<LegalTextOptions> options, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);

        _development = environment.IsDevelopment();
        Facts = options.Value;
        PublishedOn = DateOnly.TryParseExact(Facts.PublishedOn?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

        var facts = new List<string>();
        Require(facts, nameof(LegalTextOptions.ControllerName), Facts.ControllerName);
        Require(facts, nameof(LegalTextOptions.ControllerAddress), Facts.ControllerAddress);
        Require(facts, nameof(LegalTextOptions.ContactEmail), Facts.ContactEmail);
        Require(facts, nameof(LegalTextOptions.ContactPhone), Facts.ContactPhone);
        Require(facts, nameof(LegalTextOptions.HostingProvider), Facts.HostingProvider);
        if (PublishedOn is null)
            facts.Add(Key(nameof(LegalTextOptions.PublishedOn)));
        RequireDone(facts, nameof(LegalTextConfirmations.ServerInTurkey), Facts.Confirmed.ServerInTurkey);
        RequireDone(facts, nameof(LegalTextConfirmations.GoogleTransferContract), Facts.Confirmed.GoogleTransferContract);

        var user = new List<string>(facts);
        RequireDone(user, nameof(LegalTextConfirmations.ServerLogs90Days), Facts.Confirmed.ServerLogs90Days);
        RequireDone(user, nameof(LegalTextConfirmations.OrderCustomerData30Days), Facts.Confirmed.OrderCustomerData30Days);
        RequireDone(user, nameof(LegalTextConfirmations.PageFilesFromOwnServer), Facts.Confirmed.PageFilesFromOwnServer);
        MissingForUserTexts = user;

        var contact = new List<string>(facts);
        RequireDone(contact, nameof(LegalTextConfirmations.ContactMessages90Days), Facts.Confirmed.ContactMessages90Days);
        MissingForContactNotice = contact;
    }

    public LegalTextOptions Facts { get; }

    /// <summary>The configured publication day; null when it is missing or not a <c>yyyy-MM-dd</c> date.</summary>
    public DateOnly? PublishedOn { get; }

    /// <summary>The configuration keys the terms, the users' privacy notice and the cookie policy still wait for.</summary>
    public IReadOnlyList<string> MissingForUserTexts { get; }

    /// <summary>The configuration keys the contact form's privacy notice still waits for.</summary>
    public IReadOnlyList<string> MissingForContactNotice { get; }

    /// <summary>The legal texts are shown and linked, and the terms are asked for in signup and the pilot invitation.</summary>
    public bool UserTextsAreOpen => MissingForUserTexts.Count == 0 || _development;

    /// <summary>The contact form and its privacy notice are shown.</summary>
    public bool ContactNoticeIsOpen => MissingForContactNotice.Count == 0 || _development;

    /// <summary>
    /// The contact page names who runs Wasla, with address and phone number: as soon as the first text is published that
    /// sends its reader there for the address.
    /// </summary>
    public bool ContactDetailsAreOpen => UserTextsAreOpen || ContactNoticeIsOpen;

    private static void Require(List<string> missing, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            missing.Add(Key(name));
    }

    private static void RequireDone(List<string> missing, string name, string? value)
    {
        if (!bool.TryParse(value?.Trim(), out var done) || !done)
            missing.Add(Key($"{nameof(LegalTextOptions.Confirmed)}:{name}"));
    }

    private static string Key(string name) => $"{LegalTextOptions.SectionName}:{name}";
}
