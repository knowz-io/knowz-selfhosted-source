namespace Knowz.SelfHosted.Application.Services;

/// <summary>
/// Plaintext knowledge APIs must not mutate, index, or delete a sealed envelope.
/// </summary>
public sealed class SealedItemLockedException : InvalidOperationException
{
    internal static SealedItemLockedException OrdinaryWriteUnavailable() =>
        new("This operation requires verified ordinary custody for its vault and records.");

    private SealedItemLockedException(string message) : base(message) { }

    public SealedItemLockedException()
        : base("This item is a preserved locked envelope. Use the encrypted lifecycle API. The server does not decrypt it.")
    {
    }
}
