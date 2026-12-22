using System;
using System.Collections.Concurrent;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    /// <summary>
    /// "Assigned since" per locker, from 122 LockerOccupied / 192 LockerFreed events (AEOS LockerInfo has no assignment time).
    /// Filled by a startup look-back scan and then kept current by the event watcher. In memory only.
    /// </summary>
    public class LockerAssignmentTracker
    {
        private readonly ConcurrentDictionary<long, AssignmentRecord> records = new ConcurrentDictionary<long, AssignmentRecord>();

        /// <summary>Start of the look-back window in AEOS local time (null until the scan has started).</summary>
        public DateTime? LookbackStartLocal { get; set; }
        public bool ScanCompleted { get; set; }
        public int ScannedEvents { get; set; }

        public void Record(long lockerId, AeosLockerEvent evt)
        {
            var record = new AssignmentRecord(evt.Id, evt.TypeId == AeosEventTypes.LockerOccupied, evt.CarrierId ?? 0, evt.LocalTime, evt.UtcTime);
            records.AddOrUpdate(lockerId, record, (_, existing) => record.EventId > existing.EventId ? record : existing);
        }

        /// <summary>
        /// The assignment start of a locker currently assigned to <paramref name="assignedTo"/>, or null if unknown
        /// (assigned before the look-back window, or the scan has not finished).
        /// </summary>
        public AssignmentRecord? GetCurrentAssignment(long lockerId, long assignedTo)
        {
            if (assignedTo <= 0)
            {
                return null;
            }
            return records.TryGetValue(lockerId, out var r) && r.Occupied && r.CarrierId == assignedTo ? r : null;
        }
    }

    public sealed record AssignmentRecord(long EventId, bool Occupied, long CarrierId, DateTime LocalTime, DateTime UtcTime);
}
