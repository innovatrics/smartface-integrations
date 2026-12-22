using System.Threading.Tasks;
using System.Collections.Generic;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards
{
    public interface IDataOrchestrator
    {
        /// <summary>
        /// True after <see cref="GetLockersData"/> has completed successfully at least once since process start.
        /// </summary>
        bool IsInitialAeosDataLoaded { get; }

        Task GetLockersData();
        Task<LockerAnalytics> GetLockerAnalytics();
        Task<IList<AeosMember>> GetEmployees(); 
        Task<IList<AeosIdentifierType>> GetIdentifierTypes();
        Task<IList<AeosIdentifier>> GetIdentifiersPerType(long identifierType);
        Task<AeosMember?> GetEmployeeByIdentifier(string identifier);
        Task<AeosMember?> GetEmployeeByEmail(string email);
        Task<AssignmentChangesResponse> GetAssignmentChanges();
        Task<GroupAssignmentEmailSummary?> GetGroupAssignmentEmailSummary(long groupId);

        /// <summary>
        /// Read-only view of the in-memory AEOS cache (lists are replaced, never mutated, on each full reload).
        /// Used by the infopoint screens, which must never call AEOS on a screen request.
        /// </summary>
        LockerCacheSnapshot GetLockerCache();

        /// <summary>
        /// Applies an assignment change seen in an AEOS event (122 LockerOccupied / 192 LockerFreed) to the cached locker,
        /// so screens do not wait for the next full reload. <paramref name="carrierId"/> 0 = freed.
        /// Returns false when the locker is not in the cache.
        /// </summary>
        bool ApplyLockerAssignment(long lockerId, long carrierId);
    }

    public sealed class LockerCacheSnapshot
    {
        public IList<AeosLockers> Lockers { get; init; } = new List<AeosLockers>();
        public IList<AeosLockerGroups> Groups { get; init; } = new List<AeosLockerGroups>();
        public IList<AeosMember> Employees { get; init; } = new List<AeosMember>();
        /// <summary>Identifiers of the SmartFace integration type (biometric), used to tell a face login from a badge login.</summary>
        public IList<AeosIdentifier> BiometricIdentifiers { get; init; } = new List<AeosIdentifier>();
        public bool IsLoaded { get; init; }
    }
}