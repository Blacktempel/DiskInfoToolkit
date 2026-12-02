/*
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 *
 * Copyright (c) 2026 Florian K.
 */

using DiskInfoToolkit.Constants;
using DiskInfoToolkit.Core;
using DiskInfoToolkit.Devices;
using DiskInfoToolkit.Utilities;

namespace DiskInfoToolkit.Probes
{
    /// <summary>
    /// Probes NVMe SMART health information for physical member drives behind AMD-RAID controllers.
    /// </summary>
    public static class AmdRaidNvmeProbe
    {
        #region Public

        public static bool TryPopulateData(StorageDevice device, IStorageIoControl ioControl) => TryQuerySmartLog(device, ioControl, true);

        public static bool TryRefreshSmartLog(StorageDevice device, IStorageIoControl ioControl) => TryQuerySmartLog(device, ioControl, false);

        #endregion

        #region Private

        private static bool TryQuerySmartLog(StorageDevice device, IStorageIoControl ioControl, bool updateStaticIdentity)
        {
            if (!CanProbeMember(device) || ioControl is not IRawDeviceOffsetIo offsetIo)
            {
                return false;
            }

            string configPath = ResolveConfigPath(device);
            using var handle = AmdRcConfigProtocol.OpenSession(ioControl, offsetIo, configPath, out uint sessionId);
            if (handle == null || handle.IsInvalid
                || !AmdRcConfigProtocol.TryReadConfigSnapshot(offsetIo, handle, sessionId, out uint configSequence, out var entries)
                || !TryMatchEntry(device, entries, out var matchedEntry)
                || !AmdRcConfigProtocol.TryReadNvmeSmartLog(offsetIo, handle, sessionId, configSequence, matchedEntry.DiskGuid, matchedEntry.DiskMeta, out var smartLogData))
            {
                return false;
            }

            if (updateStaticIdentity)
            {
                if (string.IsNullOrWhiteSpace(device.ProductName)) device.ProductName = matchedEntry.Model ?? string.Empty;
                if (string.IsNullOrWhiteSpace(device.DisplayName)) device.DisplayName = matchedEntry.Model ?? string.Empty;
                if (string.IsNullOrWhiteSpace(device.ProductRevision)) device.ProductRevision = matchedEntry.Firmware ?? string.Empty;
                if (string.IsNullOrWhiteSpace(device.SerialNumber)) device.SerialNumber = matchedEntry.Serial ?? string.Empty;
                if ((!device.DiskSizeBytes.HasValue || device.DiskSizeBytes.Value == 0) && matchedEntry.SectorCount > 0)
                {
                    device.DiskSizeBytes = checked(matchedEntry.SectorCount * 512UL);
                    device.CapacitySource = "AMD-RAID Configuration";
                }
            }

            device.Nvme.SmartLogData = smartLogData;
            NvmeSmartLogParser.ApplySmartLog(device, smartLogData);

            device.SupportsSmart = true;
            device.TransportKind = StorageTransportKind.Nvme;
            device.BusType = StorageBusType.Nvme;
            device.AlternateDevicePath = configPath;
            if (string.IsNullOrWhiteSpace(device.Controller.Kind))
            {
                device.Controller.Kind = ControllerKindNames.AmdRaid;
            }

            ProbeTraceRecorder.Add(device, $"AMD-RAID path: NVMe SMART log retrieved via {configPath}.");
            return true;
        }

        private static bool CanProbeMember(StorageDevice device) =>
            device != null
            && device.Controller.Family == StorageControllerFamily.AmdRaid
            && (StartsWith(device.DeviceInstanceID, AmdRcConfigProtocol.DeviceInstanceIdPrefix)
                || StartsWith(device.DevicePath, AmdRcConfigProtocol.RcConfigPathPrefix)
                || StartsWith(device.AlternateDevicePath, AmdRcConfigProtocol.RcConfigPathPrefix)
                || device.BusType == StorageBusType.Nvme
                || device.TransportKind == StorageTransportKind.Nvme);

        private static string ResolveConfigPath(StorageDevice device) =>
            StartsWith(device.DevicePath, AmdRcConfigProtocol.RcConfigPathPrefix) ? device.DevicePath
            : StartsWith(device.AlternateDevicePath, AmdRcConfigProtocol.RcConfigPathPrefix) ? device.AlternateDevicePath
            : AmdRcConfigProtocol.BuildDevicePath(0);

        private static bool StartsWith(string value, string prefix) =>
            !string.IsNullOrWhiteSpace(value) && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

        private static bool TryMatchEntry(StorageDevice device, List<AmdRcConfigProtocol.PhysicalDiskEntry> entries, out AmdRcConfigProtocol.PhysicalDiskEntry matchedEntry)
        {
            matchedEntry = default;
            if (entries == null || entries.Count == 0)
            {
                return false;
            }

            if (AmdRcConfigProtocol.TryParseDiskGuidFromDeviceInstanceId(device.DeviceInstanceID, out ulong targetGuid))
            {
                foreach (var entry in entries)
                {
                    if (entry.DiskGuid == targetGuid)
                    {
                        matchedEntry = entry;
                        return true;
                    }
                }
            }

            string normalizedDeviceSerial = AmdRcConfigProtocol.NormalizeSerial(device.SerialNumber);
            if (!string.IsNullOrWhiteSpace(normalizedDeviceSerial))
            {
                foreach (var entry in entries)
                {
                    if ((entry.IsNvme || string.IsNullOrWhiteSpace(entry.BusType))
                        && string.Equals(normalizedDeviceSerial, AmdRcConfigProtocol.NormalizeSerial(entry.Serial), StringComparison.OrdinalIgnoreCase))
                    {
                        matchedEntry = entry;
                        return true;
                    }
                }
            }

            return false;
        }

        #endregion
    }
}
