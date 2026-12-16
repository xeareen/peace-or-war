using System;

namespace PeaceOrWar.Net
{
    /// <summary>Host asks every client to save its own colony and upload it (step 3).</summary>
    public sealed class SaveRequest
    {
        public string MatchId { get; set; } = "";
        public bool Dialog { get; set; }
    }

    public sealed class SaveUploadStart
    {
        public int FactionId { get; set; }
        public string MatchId { get; set; } = "";
        public int Tick { get; set; }
        public int Bytes { get; set; }
    }

    public sealed class SaveUploadChunk
    {
        public int Offset { get; set; }
        public string Data { get; set; } = "";
    }

    public sealed class SaveUploadDone
    {
        public int FactionId { get; set; }
        public string MatchId { get; set; } = "";
        public int Tick { get; set; }
    }

    public sealed class SaveFailed
    {
        public int FactionId { get; set; }
        public string Reason { get; set; } = "";
    }

    public sealed class SaveInfoRequest
    {
        public string MatchId { get; set; } = "";
    }

    public sealed class SaveInfoReply
    {
        public bool Exists { get; set; }
        public int Tick { get; set; }
        public int Bytes { get; set; }
        public string Sha { get; set; } = "";
        public string MatchId { get; set; } = "";
    }

    public sealed class SaveFetchRequest
    {
        public string MatchId { get; set; } = "";
    }

    public sealed class SaveFetchStart
    {
        public string MatchId { get; set; } = "";
        public int Tick { get; set; }
        public string Sha { get; set; } = "";
        public int Bytes { get; set; }
    }

    public sealed class SaveFetchChunk
    {
        public int Offset { get; set; }
        public string Data { get; set; } = "";
    }

    public sealed class SaveFetchDone
    {
        public int Tick { get; set; }
        public string Sha { get; set; } = "";
    }
}