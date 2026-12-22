using Wasla.Application.PlatformConnections;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Ui;

namespace Wasla.Web.Models.PlatformConnections;

public sealed class PlatformConnectionListViewModel
{
    /// <summary>The tenant's connections, in display order, with their state derived on the server.</summary>
    public List<Row> Connections { get; set; } = new();

    /// <summary>Platforms Wasla supports that this tenant has not connected; each can be connected once.</summary>
    public List<FoodPlatform> Connectable { get; set; } = new();

    /// <summary>Set only while Platform Connections is the user's current guided-setup section.</summary>
    public Wasla.Web.Models.GuidedSetup.GuidedSetupSectionPanelViewModel? GuidedSetup { get; set; }

    public sealed class Row
    {
        public Guid Id { get; set; }
        public FoodPlatform Platform { get; set; }
        public string StoreId { get; set; } = string.Empty;
        public PlatformConnectionListState State { get; set; }

        /// <summary>Yemeksepeti only (WAS-328): why its setup stopped, which decides its sentence and next step.</summary>
        public YemeksepetiLinkProblem? YemeksepetiProblem { get; set; }

        public PlatformConnectionListTime TimeKind { get; set; }

        /// <summary>The time under the state, in Turkey local time as the other tenant pages show it; null for none.</summary>
        public ReceivedAtTimeModel? Time { get; set; }
    }
}
