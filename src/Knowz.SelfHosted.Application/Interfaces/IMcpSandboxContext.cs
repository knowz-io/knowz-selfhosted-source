namespace Knowz.SelfHosted.Application.Interfaces;

/// <summary>
/// Per-request vault sandbox established by <c>Knowz.MCP</c> via the authenticated
/// <c>X-Knowz-Mcp-Sandbox-Vault-Id</c> header. When <see cref="SandboxVaultId"/> is set,
/// all vault, knowledge, topic, entity, file, and search/ask endpoints MUST restrict
/// visibility and mutations strictly to that single vault.
/// </summary>
public interface IMcpSandboxContext
{
    Guid? SandboxVaultId { get; set; }
    bool IsSandboxed => SandboxVaultId.HasValue;
}

public sealed class McpSandboxContext : IMcpSandboxContext
{
    public Guid? SandboxVaultId { get; set; }
}
