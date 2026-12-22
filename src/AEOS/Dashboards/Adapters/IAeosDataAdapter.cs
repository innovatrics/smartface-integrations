using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using ServiceReference;


namespace Innovatrics.SmartFace.Integrations.AeosDashboards
{
    public interface IAeosDataAdapter
    {

        Task<IList<AeosLockers>> GetLockers();
        Task<IList<AeosLockerGroups>> GetLockerGroups();
        Task<IList<ServiceReference.LockerAuthorisationGroupInfo>> GetLockerAuthorisationGroups();
        Task<IList<AeosMember>> GetEmployees();
        Task<IList<AeosIdentifierType>> GetIdentifierTypes();
        Task<IList<AeosIdentifier>> GetIdentifiersPerType(long identifierType);
        Task<IList<AeosMember>> GetEmployeesByIdentifier(string identifier);
        Task<bool> ReleaseLocker(long lockerId);
        Task<IList<ServiceReference.TemplateInfo>> GetTemplates(string unitOfAuthType);
        Task<bool> AssignLocker(long lockerId, long carrierId, int lockerAuthorisationGroupNetworkId, long lockerAuthorisationPresetId);
        Task<bool> UnlockLocker(long lockerId);
        Task<IList<LockerAccessEvent>> GetLockerAccessEvents(DateTime fromDateTime);

        // Read-only AEOS lookups (find* calls only)
        Task<IList<ServiceReference.EventInfo>> GetEvents(DateTime fromDateTime, DateTime? untilDateTime = null, long[]? eventTypeIds = null, long? greaterThanId = null, string? hostNameLike = null, int maxRecords = 500);
        /// <summary>Read-only: the carrier's authorisation profile (templates per unit of authorisation, e.g. AuthorisationLocker).</summary>
        Task<ServiceReference.ProfileInfo?> GetCarrierProfile(long carrierId);
    }
}