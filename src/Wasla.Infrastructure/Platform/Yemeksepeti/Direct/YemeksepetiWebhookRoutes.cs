namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// The paths of the Yemeksepeti receiver that more than one place needs. The public path and the path inside Wasla.Api
/// are the same.
/// </summary>
public static class YemeksepetiWebhookRoutes
{
    /// <summary>The receiver's route prefix; <c>https://api.wasla.tr/webhooks/yemeksepeti</c> in production.</summary>
    public const string Prefix = "webhooks/yemeksepeti";

    /// <summary>
    /// The route below <see cref="Prefix"/> that Wasla's own check of its public address calls (WAS-344). It answers 204
    /// while the receiver is on, which nothing in front of Wasla.Api answers: the public proxy answers the bare prefix
    /// itself with 200, so that address proves nothing about Wasla.Api.
    /// </summary>
    public const string Ready = "ready";

    /// <summary>The check's whole path.</summary>
    public const string ReadyPath = "/" + Prefix + "/" + Ready;
}
