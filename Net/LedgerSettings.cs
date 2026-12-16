namespace PeaceOrWar.Net
{
    /// <summary>
    /// Host-side switch for the daily colony ledger. It is set in the main-menu server dialog
    /// before the server opens and is announced to joining clients in HandshakeAck.LedgerEnabled.
    /// Default on: the ledger is the audit trail used to decide rollbacks.
    /// </summary>
    internal static class LedgerSettings
    {
        public static bool Enabled = true;
    }
}
