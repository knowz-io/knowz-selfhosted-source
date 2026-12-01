namespace Knowz.SelfHosted.Infrastructure.Data.Entities;

/// <summary>The last acknowledged item revision on each side of a saved vault connection.</summary>
public class VaultSyncItemState
{
    public Guid VaultSyncLinkId { get; set; }
    public Guid RemoteId { get; set; }
    public Guid LocalId { get; set; }
    public string LocalDigest { get; set; } = "";
    public string RemoteDigest { get; set; } = "";
}
