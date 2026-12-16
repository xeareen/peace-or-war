namespace PeaceOrWar.Net
{
    /// <summary>Host tells clients it is leaving the session (before the socket closes).</summary>
    public sealed class HostLeaving
    {
        public string Reason { get; set; } = "";
        public int ShutdownMs { get; set; }
    }
}
