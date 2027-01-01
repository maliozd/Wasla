namespace Wasla.Web.Models.OwnChannel;

/// <summary>How many options of a group the customer chooses (_ChoiceRule.cshtml). Only the two numbers are posted.</summary>
/// <param name="Id">The start of the fields' ids.</param>
/// <param name="ErrorId">The id of the sentence that says why the numbers were refused.</param>
public sealed record ChoiceRuleFields(string Id, string MinName, string MaxName, string? Min, string? Max, bool Invalid, string ErrorId);
