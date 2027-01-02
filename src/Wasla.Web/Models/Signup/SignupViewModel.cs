using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Rendering;
using Wasla.Application.Abstractions.Billing;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Signup;
using Wasla.Web.Validation;

namespace Wasla.Web.Models.Signup;

/// <summary>
/// The signup page. The form fields below remain for labels and the old form; from WAS-192 the page saves its steps
/// through the JSON draft API (<see cref="SignupDraftEndpoints"/>) and no longer posts this model.
/// </summary>
public sealed class SignupViewModel
{
    [Display(Name = "Signup.Plan")]
    public string PlanCode { get; set; } = WaslaPlanCodes.Starter;

    [Display(Name = "Signup.BillingPeriod")]
    public string BillingPeriod { get; set; } = "Monthly";

    [Required(ErrorMessage = "Validation.BusinessNameRequired")]
    [Display(Name = "Signup.BusinessName")]
    public string BusinessName { get; set; } = string.Empty;

    [Display(Name = "Signup.BusinessType")]
    public List<string> SelectedBusinessTypeCodes { get; set; } = [];

    [Required(ErrorMessage = "Validation.SlugRequired")]
    [RegularExpression("^[a-z0-9][a-z0-9_-]*$", ErrorMessage = "Validation.SlugInvalid")]
    [Display(Name = "Signup.Slug")]
    public string Slug { get; set; } = string.Empty;

    [Required(ErrorMessage = "Validation.Required")]
    [Display(Name = "Signup.Country")]
    public string Country { get; set; } = string.Empty;

    [Required(ErrorMessage = "Validation.CityRequired")]
    [Display(Name = "Signup.CityLabel")]
    public int? CityId { get; set; }

    [Required(ErrorMessage = "Validation.DistrictRequired")]
    [Display(Name = "Signup.DistrictLabel")]
    public int? DistrictId { get; set; }

    public int? NeighborhoodId { get; set; }

    public int? StreetId { get; set; }

    public string? City { get; set; }

    public string? District { get; set; }

    // Required for a Türkiye address; any name is accepted, with or without a catalog id (NeighborhoodId).
    [Required(ErrorMessage = "Validation.NeighborhoodRequired")]
    [Display(Name = "Signup.Address.NeighborhoodLabel")]
    public string? Neighborhood { get; set; }

    [Required(ErrorMessage = "Validation.StreetAddressRequired")]
    [Display(Name = "Signup.Address.StreetLabel")]
    public string? StreetAddress { get; set; }

    [Display(Name = "Signup.BuildingNumber")]
    public string? BuildingNumber { get; set; }

    [Display(Name = "Signup.Floor")]
    public string? Floor { get; set; }

    [Display(Name = "Signup.DoorNumber")]
    public string? DoorNumber { get; set; }

    [Display(Name = "Signup.AddressNote")]
    public string? AddressNote { get; set; }

    [Display(Name = "Signup.PostalCode")]
    public string? PostalCode { get; set; }

    [Display(Name = "Signup.LocationUrl")]
    public string? LocationUrl { get; set; }

    [Display(Name = "Signup.BusinessPhoneType")]
    public string BusinessPhoneType { get; set; } = "Mobile";

    [Required(ErrorMessage = "Validation.Required")]
    [Display(Name = "Signup.BusinessPhone")]
    public string BusinessPhone { get; set; } = string.Empty;

    [OptionalEmailAddress]
    [Display(Name = "Signup.BusinessEmail")]
    public string? BusinessEmail { get; set; }

    [Required(ErrorMessage = "Validation.FullNameRequired")]
    [Display(Name = "Signup.OwnerFullName")]
    public string OwnerFullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Validation.EmailRequired")]
    [EmailAddress(ErrorMessage = "Validation.EmailInvalid")]
    [Display(Name = "Signup.OwnerEmail")]
    public string OwnerEmail { get; set; } = string.Empty;

    [Display(Name = "Signup.OwnerPhone")]
    public string? OwnerPhone { get; set; }

    [Required(ErrorMessage = "Validation.PasswordRequired")]
    [MinLength(8, ErrorMessage = "Validation.PasswordMinLength")]
    [DataType(DataType.Password)]
    [Display(Name = "Signup.Password")]
    public string Password { get; set; } = string.Empty;

    [Required(ErrorMessage = "Validation.ConfirmPasswordRequired")]
    [Compare(nameof(Password), ErrorMessage = "Validation.PasswordMismatch")]
    [DataType(DataType.Password)]
    [Display(Name = "Signup.ConfirmPassword")]
    public string ConfirmPassword { get; set; } = string.Empty;

    /// <summary>The domain the tenant address is built under: <c>{slug}.{ApplicationBaseDomain}</c> (WAS-66).</summary>
    public string ApplicationBaseDomain { get; set; } = string.Empty;

    public IReadOnlyList<SelectListItem> PlanOptions { get; set; } = Array.Empty<SelectListItem>();

    public IReadOnlyList<SignupBusinessTypeOption> BusinessTypeOptions { get; set; } = Array.Empty<SignupBusinessTypeOption>();

    public IReadOnlyList<SignupBusinessCategoryGroup> BusinessCategories { get; set; } = Array.Empty<SignupBusinessCategoryGroup>();

    public IReadOnlyList<SignupCityOption> Cities { get; set; } = Array.Empty<SignupCityOption>();

    public IReadOnlyList<SelectListItem> CityOptions { get; set; } = Array.Empty<SelectListItem>();

    public IReadOnlyList<SelectListItem> DistrictOptions { get; set; } = Array.Empty<SelectListItem>();

    public bool IsContactSalesPlan { get; set; }

    /// <summary>
    /// True only where the payment simulator exists (<see cref="Security.CheckoutPaymentSimulator"/>). Set by the
    /// server for every render of the form and never taken from the posted form.
    /// </summary>
    [BindNever]
    public bool IsPaymentSimulatorAvailable { get; set; }

    /// <summary>
    /// The Central Admin plan prices in effect (WAS-147), monthly and yearly separately. Set by the server for every
    /// render of the form and never taken from the posted form; a plan and period without a price is absent.
    /// </summary>
    [BindNever]
    public IReadOnlyList<BillingPriceQuote> PlanPrices { get; set; } = Array.Empty<BillingPriceQuote>();

    // --- Registration draft page (WAS-192). Set by the server for every render; never bound from a request. ----------

    /// <summary>
    /// The browser's draft as <c>GET /signup/draft</c> returns it, so a reload restores the steps. <c>Exists</c> is false
    /// without a live draft. Embed it with <c>Json.Serialize</c> (camelCase, HTML-safe escaping).
    /// </summary>
    [BindNever]
    public SignupDraftStateResponse InitialDraft { get; set; } = new();

    /// <summary>The draft API URLs the page script calls.</summary>
    [BindNever]
    public SignupDraftEndpoints? Endpoints { get; set; }

    /// <summary>
    /// The plan the <c>?plan=</c> query asked for, normalized, when it names a known plan; otherwise null. A saved plan is
    /// in <see cref="InitialDraft"/>.
    /// </summary>
    [BindNever]
    public string? RequestedPlanCode { get; set; }

    /// <summary>False when this environment has no SMS sender: phone verification, and so the signup, cannot complete.</summary>
    [BindNever]
    public bool IsPhoneVerificationAvailable { get; set; }

    /// <summary>The digits of a verification code (approved: 6).</summary>
    [BindNever]
    public int PhoneCodeLength { get; set; } = 6;

    /// <summary>The support address the page shows (<c>Wasla:Signup:SupportEmail</c>, default <c>destek@wasla.tr</c>).</summary>
    [BindNever]
    public string SupportEmail { get; set; } = string.Empty;

    /// <summary>True while the own order channel is released: the plan step then asks for it (WAS-410).</summary>
    [BindNever]
    public bool OffersOwnChannel { get; set; }
}
