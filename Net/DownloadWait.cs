using System;
using System.Threading;
using Verse;

namespace PeaceOrWar.Net
{
    // Drives the vanilla long-event loading screen while a chunked transfer is in flight.
    // The transfer itself is pumped from the main thread; this only keeps a background
    // wait loop alive so vanilla draws its own loading window.
    internal static class DownloadWait
    {
        private const int TimeoutMs = 180000;

        private static volatile bool _done;
        private static volatile string _title = "";
        private static volatile int _doneUnits;
        private static volatile int _totalUnits;
        private static int _startMs;
        private static bool _active;

        public static bool Active { get { return _active; } }

        public static void Begin(string title)
        {
            if (_active && !_done)
            {
                if (!string.IsNullOrEmpty(title))
                {
                    _title = title;
                }
                return;
            }
            _title = title ?? "";
            _doneUnits = 0;
            _totalUnits = 0;
            _done = false;
            _active = true;
            _startMs = Environment.TickCount;
            string shown = _title;
            LongEventHandler.QueueLongEvent(Loop, shown, true, delegate (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " download wait failed: " + e);
                _done = true;
                _active = false;
            }, false, false, null);
        }

        // Text only, without restarting the wait (used when the phase changes).
        public static void SetTitle(string title)
        {
            if (!string.IsNullOrEmpty(title))
            {
                _title = title;
            }
        }

        public static void Progress(int doneUnits, int totalUnits)
        {
            if (doneUnits > _doneUnits)
            {
                _doneUnits = doneUnits;
            }
            if (totalUnits > 0)
            {
                _totalUnits = totalUnits;
            }
        }

        public static void Finish()
        {
            _done = true;
            _active = false;
        }

        public static void Reset()
        {
            _done = true;
            _active = false;
            _doneUnits = 0;
            _totalUnits = 0;
            _title = "";
        }

        private static void Loop()
        {
            while (!_done)
            {
                if (Environment.TickCount - _startMs > TimeoutMs)
                {
                    RimLog.Warning(Bootstrap.Prefix + " download wait timeout");
                    break;
                }
                int total = _totalUnits;
                string text = _title;
                if (total > 0)
                {
                    int pct = (int)((long)_doneUnits * 100L / total);
                    if (pct > 100)
                    {
                        pct = 100;
                    }
                    text = _title + " " + pct + "%";
                }
                try
                {
                    LongEventHandler.SetCurrentEventText(text);
                }
                catch
                {
                }
                Thread.Sleep(120);
            }
            _active = false;
        }
    }
}
