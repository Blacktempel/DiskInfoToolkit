/*
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 *
 * Copyright (c) 2026 Florian K.
 */

using DiskInfoToolkit.Constants;
using DiskInfoToolkit.Devices;
using DiskInfoToolkit.Probes;
using DiskInfoToolkit.Utilities;

namespace DiskInfoToolkit.Core
{
    /// <summary>
    /// Enumerates physical NVMe member disks hidden behind AMD-RAID controllers via <c>\\.\RCConfigN</c>.
    /// </summary>
    internal static class AmdRaidNvmeMemberEnumerator
    {
        #region Public

        public static void Enumerate(List<StorageDevice> devices, IStorageIoControl ioControl, out List<StorageDevice> detectedDevices)
        {
            detectedDevices = new List<StorageDevice>();
            if (devices == null || ioControl is not IRawDeviceOffsetIo offsetIo || devices.Count == 0)
            {
                return;
            }

            var representative = devices.FirstOrDefault(IsControllerCandidate);
            if (representative == null)
            {
                return;
            }

            var existingSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedTargets = new HashSet<int>();
            foreach (var device in devices)
            {
                if (device == null)
                {
                    continue;
                }

                var serial = AmdRcConfigProtocol.NormalizeSerial(device.SerialNumber);
                if (!string.IsNullOrWhiteSpace(serial))
                {
                    existingSerials.Add(serial);
                }

                if (device.Scsi.PortNumber.HasValue && device.Scsi.PathID.HasValue && device.Scsi.TargetID.HasValue)
                {
                    usedTargets.Add((device.Scsi.PortNumber.Value << 16) | (device.Scsi.PathID.Value << 8) | device.Scsi.TargetID.Value);
                }
            }

            var seenDiskGuids = new HashSet<ulong>();
            byte portNumber = representative.Scsi.PortNumber ?? 0;

            for (int controllerIndex = 0; controllerIndex < AmdRcConfigProtocol.MaxControllers; ++controllerIndex)
            {
                string configPath = AmdRcConfigProtocol.BuildDevicePath(controllerIndex);
                using var handle = AmdRcConfigProtocol.OpenSession(ioControl, offsetIo, configPath, out uint sessionId);
                if (handle == null || handle.IsInvalid)
                {
                    if (controllerIndex > 0)
                    {
                        break;
                    }

                    continue;
                }

                if (!AmdRcConfigProtocol.TryReadConfigSnapshot(offsetIo, handle, sessionId, out uint configSequence, out var entries))
                {
                    continue;
                }

                byte pathId = (byte)controllerIndex;
                foreach (var entry in entries)
                {
                    if ((!entry.IsNvme && !string.IsNullOrWhiteSpace(entry.BusType)) || !seenDiskGuids.Add(entry.DiskGuid))
                    {
                        continue;
                    }

                    string normalizedSerial = AmdRcConfigProtocol.NormalizeSerial(entry.Serial);
                    if (!string.IsNullOrWhiteSpace(normalizedSerial) && existingSerials.Contains(normalizedSerial))
                    {
                        continue;
                    }

                    if (!AmdRcConfigProtocol.TryReadNvmeSmartLog(offsetIo, handle, sessionId, configSequence, entry.DiskGuid, entry.DiskMeta, out _))
                    {
                        continue;
                    }

                    byte targetId = AllocateUniqueTargetId(portNumber, pathId, (byte)(entry.DiskMeta & 0xFFU), usedTargets);
                    var memberDevice = CreateMemberDevice(representative, configPath, entry, portNumber, pathId, targetId);

                    ProbeTraceRecorder.Add(memberDevice, $"Synthetic AMD-RAID NVMe member created from {configPath} (GUID {entry.DiskGuid:X16}).");
                    detectedDevices.Add(memberDevice);

                    if (!string.IsNullOrWhiteSpace(normalizedSerial))
                    {
                        existingSerials.Add(normalizedSerial);
                    }
                }
            }
        }

        #endregion

        #region Private

        private static bool IsControllerCandidate(StorageDevice device) =>
            device != null && (device.Controller.Family == StorageControllerFamily.AmdRaid
                || StringUtil.EqualsAny(device.Controller.Service ?? string.Empty, ControllerServiceGroups.AmdRaidControllerServices));

        private static StorageDevice CreateMemberDevice(
            StorageDevice representative,
            string configPath,
            AmdRcConfigProtocol.PhysicalDiskEntry entry,
            byte portNumber,
            byte pathId,
            byte targetId)
        {
            var device = new StorageDevice
            {
                DevicePath = configPath,
                AlternateDevicePath = configPath,
                DeviceInstanceID = AmdRcConfigProtocol.BuildDeviceInstanceId(entry.DiskGuid),
                ParentInstanceID = representative.ParentInstanceID ?? string.Empty,
                DisplayName = StringUtil.FirstNonEmpty(entry.Model, StorageTextConstants.NvmeDrive),
                ProductName = entry.Model ?? string.Empty,
                ProductRevision = entry.Firmware ?? string.Empty,
                SerialNumber = entry.Serial ?? string.Empty,
                DeviceDescription = StorageTextConstants.DiskDrive,
                DeviceTypeLabel = StorageTextConstants.NvmeDrive,
                BusType = StorageBusType.Nvme,
                TransportKind = StorageTransportKind.Nvme,
                ProbeStrategy = ProbeStrategy.RaidProbe,
                CapacitySource = entry.SectorCount > 0 ? "AMD-RAID Configuration" : string.Empty,
                DiskSizeBytes = entry.SectorCount > 0 ? checked(entry.SectorCount * 512UL) : null
            };

            device.Controller.Service = representative.Controller.Service;
            device.Controller.Class = representative.Controller.Class;
            device.Controller.Kind = ControllerKindNames.AmdRaid;
            device.Controller.Family = StorageControllerFamily.AmdRaid;
            device.Controller.Name = representative.Controller.Name;
            device.Controller.HardwareID = representative.Controller.HardwareID;
            device.Controller.Identifier = representative.Controller.Identifier;
            device.Controller.VendorID = representative.Controller.VendorID;
            device.Controller.DeviceID = representative.Controller.DeviceID;
            device.Controller.Revision = representative.Controller.Revision;
            device.Controller.VendorName = representative.Controller.VendorName;
            device.Controller.DeviceName = representative.Controller.DeviceName;
            device.Controller.IsUsbStyleHardwareID = representative.Controller.IsUsbStyleHardwareID;

            device.Scsi.PortNumber = portNumber;
            device.Scsi.PathID = pathId;
            device.Scsi.TargetID = targetId;
            device.Scsi.Lun = 0;

            return device;
        }

        private static byte AllocateUniqueTargetId(byte portNumber, byte pathId, byte preferredTargetId, HashSet<int> usedTargets)
        {
            for (int attempt = 0; attempt < 256; ++attempt)
            {
                byte candidate = (byte)((preferredTargetId + attempt) & 0xFF);
                if (usedTargets.Add((portNumber << 16) | (pathId << 8) | candidate))
                {
                    return candidate;
                }
            }

            return preferredTargetId;
        }

        #endregion
    }
}
