namespace Wasla.Domain.Enums;

/// <summary>
/// A stored value of earlier releases; no code decides anything by it any more (WAS-47).
/// Every tenant is <see cref="Live"/>, a new one from the start (WAS-47). Earlier releases started a new tenant in
/// <see cref="Setup"/>, where orders are synchronized and kept but nothing is accepted or printed automatically; the
/// migration <c>MoveSetupTenantsLive</c> takes those tenants live. Nothing writes Setup any more, and a tenant
/// still stored in it is not held back.
/// <para>
/// <see cref="Live"/> is 0 on purpose: every settings row that predates this value, every tenant without a settings
/// row, and every row created later for such a tenant reads as Live, so existing restaurants keep operating.
/// </para>
/// </summary>
public enum TenantOperationalMode
{
    Live = 0,
    Setup = 1
}
