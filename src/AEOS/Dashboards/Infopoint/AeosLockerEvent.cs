using System;
using System.Collections.Generic;
using System.Linq;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    /// <summary>AEOS event type ids used by the infopoint feature (as observed on an AEOS server).</summary>
    public static class AeosEventTypes
    {
        public const long LockerOccupied = 122;
        public const long LockerFreed = 192;
        public const long LockerAccess = 236;
        public const long InfopointLogout = 237;
        public const long InfopointLogin = 238;

        public static readonly long[] Watched = { InfopointLogin, InfopointLogout, LockerAccess, LockerOccupied, LockerFreed };
        public static readonly long[] Assignment = { LockerOccupied, LockerFreed };
    }

    /// <summary>A parsed AEOS event. <see cref="LocalTime"/> is AEOS server local time; <see cref="UtcTime"/> is converted.</summary>
    public sealed class AeosLockerEvent
    {
        public long Id { get; init; }
        public long TypeId { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public DateTime LocalTime { get; init; }
        public DateTime UtcTime { get; init; }
        public string HostName { get; init; } = string.Empty;
        public string? AccessPointName { get; init; }
        public long? CarrierId { get; init; }
        public string? CarrierFullName { get; init; }
        public long? IdentifierId { get; init; }
        public IReadOnlyDictionary<string, string> Attributes { get; init; } = new Dictionary<string, string>();

        public string? InfopointName => Attributes.TryGetValue("IPN", out var v) ? v : null;

        public IReadOnlyList<string> CarrierRoles =>
            Attributes.TryGetValue("CR", out var v)
                ? v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : Array.Empty<string>();

        public long? LockerId =>
            Attributes.TryGetValue("LI", out var v) && long.TryParse(v, out var id) ? id : null;

        /// <summary>Locker name: LN/N attribute, else the access point name (236 uses the locker as access point).</summary>
        public string? LockerName =>
            Attributes.TryGetValue("LN", out var ln) && !string.IsNullOrWhiteSpace(ln) ? ln
            : Attributes.TryGetValue("N", out var n) && !string.IsNullOrWhiteSpace(n) ? n
            : string.IsNullOrWhiteSpace(AccessPointName) ? null : AccessPointName;

        /// <summary>Executor of a locker action when it was not the owner (E= attribute on 236).</summary>
        public long? ExecutorCarrierId =>
            Attributes.TryGetValue("E", out var v) && long.TryParse(v, out var id) ? id : null;

        public static AeosLockerEvent From(ServiceReference.EventInfo e, TimeZoneInfo aeosTimeZone)
        {
            var local = DateTime.SpecifyKind(e.DateTime, DateTimeKind.Unspecified);
            DateTime utc;
            try
            {
                utc = TimeZoneInfo.ConvertTimeToUtc(local, aeosTimeZone);
            }
            catch (ArgumentException)
            {
                // Invalid local time (DST gap): shift by the standard offset.
                utc = DateTime.SpecifyKind(local - aeosTimeZone.BaseUtcOffset, DateTimeKind.Utc);
            }

            return new AeosLockerEvent
            {
                Id = e.Id,
                TypeId = e.EventTypeId,
                TypeName = e.EventTypeName ?? string.Empty,
                LocalTime = local,
                UtcTime = utc,
                HostName = e.HostName ?? string.Empty,
                AccessPointName = e.AccesspointName,
                CarrierId = e.CarrierIdSpecified && e.CarrierId > 0 ? e.CarrierId : null,
                CarrierFullName = e.CarrierFullName,
                IdentifierId = e.IdentifierIdSpecified && e.IdentifierId > 0 ? e.IdentifierId : null,
                Attributes = ParseAttributes(e.Attribute)
            };
        }

        /// <summary>AEOS attribute format: key=value pairs separated by "|||".</summary>
        public static IReadOnlyDictionary<string, string> ParseAttributes(string? attribute)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(attribute))
            {
                return result;
            }

            foreach (var part in attribute.Split("|||", StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = part.IndexOf('=');
                if (idx <= 0)
                {
                    continue;
                }
                result[part[..idx].Trim()] = part[(idx + 1)..].Trim();
            }
            return result;
        }
    }

    public static class AeosTime
    {
        public static TimeZoneInfo Resolve(string? id, Serilog.ILogger logger)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return TimeZoneInfo.Local;
            }
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException)
            {
                logger.Warning("[Infopoint] AEOS time zone '{TimeZone}' not found, using the local time zone {Local}", id, TimeZoneInfo.Local.Id);
                return TimeZoneInfo.Local;
            }
        }

        /// <summary>Formats a duration as "3d 4h 12m" (days only when > 0).</summary>
        public static string FormatDuration(TimeSpan span)
        {
            if (span < TimeSpan.Zero)
            {
                span = TimeSpan.Zero;
            }
            var parts = new List<string>();
            if (span.Days > 0) parts.Add($"{span.Days}d");
            if (span.Days > 0 || span.Hours > 0) parts.Add($"{span.Hours}h");
            parts.Add($"{span.Minutes}m");
            return string.Join(" ", parts);
        }
    }
}
