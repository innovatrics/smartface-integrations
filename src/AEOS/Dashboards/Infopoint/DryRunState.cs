using System;
using System.Collections.Concurrent;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    /// <summary>
    /// In-memory effects of dry-run actions, layered over the cached AEOS lockers (AssignedTo: carrier id, 0 = freed).
    /// Kept separate from the cache, so the 60 s full reload does not erase it. Cleared by Reset or a restart.
    /// </summary>
    public class DryRunState
    {
        private readonly ConcurrentDictionary<long, DryRunAssignment> overlay = new ConcurrentDictionary<long, DryRunAssignment>();

        /// <summary>The next dry-run action fails (to test the error screen). Resets itself after one use.</summary>
        public bool FailNext { get; set; }

        /// <summary>Test logins get fake "other lockers" (bike / parcel / food icons), to try the icons without real data.</summary>
        public bool FakeOtherLockers { get; set; }

        public int Count => overlay.Count;

        public void SetAssignment(long lockerId, long carrierId, DateTime sinceLocal) =>
            overlay[lockerId] = new DryRunAssignment(carrierId, sinceLocal);

        public DryRunAssignment? Get(long lockerId) => overlay.TryGetValue(lockerId, out var a) ? a : null;

        public bool ConsumeFailNext()
        {
            if (!FailNext) return false;
            FailNext = false;
            return true;
        }

        public void Reset()
        {
            overlay.Clear();
            FailNext = false;
            FakeOtherLockers = false;
        }
    }

    public sealed record DryRunAssignment(long CarrierId, DateTime SinceLocal);
}
