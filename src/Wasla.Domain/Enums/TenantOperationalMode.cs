namespace Wasla.Domain.Enums;

/// <summary>
/// Whether the restaurant is operating yet. This is tenant state, separate from each user's guided-setup choice.
/// Every tenant is <see cref="Live"/>, a new one from the start (WAS-47). Earlier releases started a new tenant in
/// <see cref="Setup"/>, where orders are synchronized and kept but nothing is accepted or printed automatically; the
/// migration <c>MoveSetupTenantsLive</c> takes those tenants live. Nothing writes Setup any more. What still reads it
/// goes with the guided setup.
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
