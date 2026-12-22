namespace Wasla.Domain.Enums;

/// <summary>Why a Yemeksepeti setup stopped. Each reason names a fixed explanation and the next step.</summary>
public enum YemeksepetiLinkProblem
{
    /// <summary>Before mapping: Yemeksepeti found no restaurant for the link or code. The restaurant corrects it.</summary>
    RestaurantNotFound = 1,

    /// <summary>After mapping: the first order came with a Remote ID Wasla does not know. An operator corrects the mapping.</summary>
    FirstOrderNotRouted = 2
}
