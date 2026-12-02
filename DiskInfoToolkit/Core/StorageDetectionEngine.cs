/*
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 *
 * Copyright (c) 2026 Florian K.
 */

using DiskInfoToolkit.Constants;
using DiskInfoToolkit.Devices;
using DiskInfoToolkit.Logging;
using DiskInfoToolkit.PCI;
using DiskInfoToolkit.Pnp;
using DiskInfoToolkit.Probes;
using DiskInfoToolkit.Usb;
using DiskInfoToolkit.Utilities;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using OS = BlackSharp.Core.Platform.OperatingSystem;

namespace DiskInfoToolkit.Core
{
    public sealed class StorageDetectionEngine
    {
        #region Constructor

        public StorageDetectionEngine(IStorageIoControl ioControl)
        {
            if (ioControl == null)
                throw new ArgumentNullException(nameof(ioControl));

            _ioControl = ioControl;
        }

        #endregion

        #region Fields

        private readonly IStorageIoControl _ioControl;


        #endregion

        #region Public

        public List<StorageDevice> GetDisks()
        {
            return GetDisks(Storage.ExcludeUsbDevices);
        }

        #endregion

        #region Internal

        internal List<StorageDevice> GetDisks(bool excludeUsbDevices)
        {
            return GetDisks(excludeUsbDevices, () => PnpDiskEnumerator.EnumerateDiskInterfaces(excludeUsbDevices));
        }

        internal List<StorageDevice> GetDisks(bool excludeUsbDevices, Func<List<PnpDiskNode>> enumerateDiskInterfaces)
        {
            List<StorageDevice> result = new List<StorageDevice>();

#if DEBUG
            var sw = Stopwatch.StartNew();
#endif

            //Enumerate disk interfaces via PnP (SetupAPI) and create initial StorageDevice objects with basic properties
            List<PnpDiskNode> diskNodes = enumerateDiskInterfaces();

#if DEBUG
            sw.Stop();
            LogSimple.LogTrace($"{nameof(PnpDiskEnumerator.EnumerateDiskInterfaces)} completed in {sw.ElapsedMilliseconds} ms.");
#endif

            foreach (var node in diskNodes)
            {
                //Create base device and map properties from PnP enumeration
                StorageDevice device = CreateBaseDevice(node);

                MapParentControllerProperties(device, node);
                ApplyControllerIdNames(device);
                ClassifyController(device);

                if (excludeUsbDevices && UsbStorageDeviceIdentifier.IsUsbDevice(device))
                {
                    continue;
                }

                //Fetch standard storage properties via Storage IOCTLs
                AttachStandardStorageProperties(device, _ioControl);

                if (excludeUsbDevices && UsbStorageDeviceIdentifier.IsUsbDevice(device))
                {
                    continue;
                }

                ApplyDeviceFilters(device);
                SelectProbeStrategy(device);

                result.Add(device);
            }

            //Intel RST SATA members
            IntelRstSataMemberEnumerator.Enumerate(result, _ioControl, out var detectedRstSataMembers);

            foreach (var member in detectedRstSataMembers)
            {
                result.AddRange(member.Volumes);
            }

            IntelRstSataMemberEnumerator.RemoveAggregateVolumes(result, detectedRstSataMembers);

            //AMD-RAID NVMe members
            AmdRaidNvmeMemberEnumerator.Enumerate(result, _ioControl, out var detectedAmdRaidMembers);

            foreach (var member in detectedAmdRaidMembers)
            {
                result.Add(member);
            }

            //Microsoft Storage Spaces
            //The Storage Spaces fallback opens unclassified PhysicalDrive paths.
            //Avoid that fallback while USB devices must not be accessed.
            if (!excludeUsbDevices)
            {
                MicrosoftStorageSpacesEnumerator.Enumerate(result, _ioControl, out var detectedMSStorageSpaces);

                foreach (var storageSpacesDevice in detectedMSStorageSpaces)
                {
                    result.Add(storageSpacesDevice);
                }
            }

            if (excludeUsbDevices)
            {
                result.RemoveAll(UsbStorageDeviceIdentifier.IsUsbDevice);
            }

            foreach (var device in result)
            {
#if DEBUG
                sw.Restart();
#endif

                if (!device.IsFiltered)
                {
                    //Probe device with appropriate strategy based on controller service and class
                    StorageProbeDispatcher.Probe(device, _ioControl);
                }

#if DEBUG
                sw.Stop();
                LogSimple.LogTrace($"Processed device '{device.DisplayName}' in {sw.ElapsedMilliseconds} ms.");
#endif
            }

            return result;
        }

        internal static void SelectProbeStrategy(StorageDevice device)
        {
            if (device.BusType == StorageBusType.Spaces)
            {
                //A Storage Space exposes a disk interface for capacity and partitions, but
                //ATA/SCSI/NVMe probes would address the virtual disk instead of its members.
                device.TransportKind = StorageTransportKind.Virtual;
                device.ProbeStrategy = ProbeStrategy.None;
                return;
            }

            string service = device.Controller.Service ?? string.Empty;
            string controllerClass = device.Controller.Class ?? string.Empty;

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.UsbMassStorageServices)
             || controllerClass.Equals(ControllerClassNames.Usb, StringComparison.OrdinalIgnoreCase)
             || device.TransportKind == StorageTransportKind.Usb
             || device.BusType == StorageBusType.Usb)
            {
                device.ProbeStrategy = ProbeStrategy.UsbProbe;
                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.SdControllerServices)
             || device.TransportKind == StorageTransportKind.Sd
             || device.TransportKind == StorageTransportKind.Mmc
             || device.BusType == StorageBusType.Sd
             || device.BusType == StorageBusType.Mmc)
            {
                device.ProbeStrategy = ProbeStrategy.SdMmcProbe;
                return;
            }

            if (ControllerServiceProbeRules.IsHighPointRocketRaidController(device))
            {
                device.Controller.Family = StorageControllerFamily.RocketRaid;
                device.ProbeStrategy = ProbeStrategy.RaidProbe;
                return;
            }

            if (ControllerServiceProbeRules.IsMegaRaidController(device))
            {
                device.Controller.Family = StorageControllerFamily.MegaRaid;
                device.ProbeStrategy = ProbeStrategy.RaidProbe;
                return;
            }

            //Intel RST / VROC controller stacks can sit in front of both NVMe and SATA media.
            //The RAID dispatcher already contains the Intel miniport, VROC, NVMe pass-through,
            //and CSMI/SATA paths, so routing these services directly to the NVMe dispatcher is too early.
            if (StringUtil.EqualsAny(service, ControllerServiceGroups.IntelRstControllerServices)
             || StringUtil.EqualsAny(service, ControllerServiceGroups.IntelRaidProbeServices)
             || device.Controller.Family == StorageControllerFamily.IntelRst
             || device.Controller.Family == StorageControllerFamily.IntelVroc)
            {
                device.ProbeStrategy = ProbeStrategy.RaidProbe;
                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.AmdRaidControllerServices)
             || device.Controller.Family == StorageControllerFamily.AmdRaid)
            {
                device.ProbeStrategy = ProbeStrategy.RaidProbe;
                return;
            }

            if (StringUtil.StartsWithAny(service, ControllerServiceGroups.SasServicePrefixes)
             || StringUtil.EqualsAny(service, ControllerServiceNames.MegaSas)
             || controllerClass.Equals(ControllerClassNames.Raid, StringComparison.OrdinalIgnoreCase)
             || controllerClass.Equals(ControllerClassNames.Sas, StringComparison.OrdinalIgnoreCase)
             || device.TransportKind == StorageTransportKind.Raid
             || device.TransportKind == StorageTransportKind.Sas
             || device.BusType == StorageBusType.RAID
             || device.BusType == StorageBusType.Sas)
            {
                device.ProbeStrategy = ProbeStrategy.RaidProbe;
                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.NvmeControllerServices)
             || device.TransportKind == StorageTransportKind.Nvme
             || device.BusType == StorageBusType.Nvme)
            {
                device.ProbeStrategy = ProbeStrategy.PciNvmeProbe;
                return;
            }

            device.ProbeStrategy = ProbeStrategy.GenericStorageProbe;
        }

        internal static void AttachStandardStorageProperties(StorageDevice device, IStorageIoControl ioControl)
        {
            AttachStandardStorageProperties(device, ioControl, true);
        }

        internal static void AttachStandardStorageProperties(StorageDevice device, IStorageIoControl ioControl, bool refreshSmartData)
        {
            if (string.IsNullOrWhiteSpace(device.DevicePath))
            {
                return;
            }

            if (ShouldSkipStandardPropertyProbing(device))
            {
                return;
            }

            var sw = new Stopwatch();
            sw.Start();

            SafeFileHandle handle = ioControl.OpenDevice(
                device.DevicePath,
                IoAccess.None,
                IoShare.All,
                IoCreation.OpenExisting,
                IoFlags.Normal);

            sw.Stop();

            if (handle == null || handle.IsInvalid)
            {
                if (OS.IsWindows())
                {
                    if (WindowsStorageIoControl.OpenDeviceTimeoutMilliseconds > 0
                     && sw.ElapsedMilliseconds >= WindowsStorageIoControl.OpenDeviceTimeoutMilliseconds)
                    {
                        device.ProbeTrace.Add($"Standard property open skipped after {sw.ElapsedMilliseconds} ms.");
                    }
                }

                return;
            }

            using (handle)
            {
                if (ShouldExecuteStandardPropertyOperation(device, StorageProbeOperation.StorageDeviceDescriptor)
                 && ioControl.TryGetStorageDeviceDescriptor(handle, out var descriptor))
                {
                    RecordStandardPropertyOperationSuccess(device, StorageProbeOperation.StorageDeviceDescriptor);

                    device.VendorName      = StringUtil.FirstNonEmpty(descriptor.VendorID, device.VendorName, string.Empty);
                    device.ProductName     = StringUtil.FirstNonEmpty(descriptor.ProductID, device.ProductName, string.Empty);
                    device.ProductRevision = StringUtil.FirstNonEmpty(descriptor.ProductRevision, device.ProductRevision, string.Empty);
                    device.SerialNumber    = StringUtil.FirstNonEmpty(descriptor.SerialNumber, device.SerialNumber, string.Empty);
                    device.BusType         = descriptor.BusType != StorageBusType.Unknown ? descriptor.BusType : device.BusType;
                    device.IsRemovable     = descriptor.RemovableMedia;
                }

                if (device.BusType == StorageBusType.Unknown
                 && ShouldExecuteStandardPropertyOperation(device, StorageProbeOperation.StorageAdapterDescriptor)
                 && ioControl.TryGetStorageAdapterDescriptor(handle, out var adapterDescriptor))
                {
                    RecordStandardPropertyOperationSuccess(device, StorageProbeOperation.StorageAdapterDescriptor);

                    device.BusType = adapterDescriptor.BusType;
                }

                if (device.BusType != StorageBusType.Spaces
                 && ShouldExecuteStandardPropertyOperation(device, StorageProbeOperation.ScsiAddress)
                 && ioControl.TryGetScsiAddress(handle, out var scsiAddress))
                {
                    RecordStandardPropertyOperationSuccess(device, StorageProbeOperation.ScsiAddress);

                    device.Scsi.PortNumber = scsiAddress.PortNumber;
                    device.Scsi.PathID     = scsiAddress.PathID;
                    device.Scsi.TargetID   = scsiAddress.TargetID;
                    device.Scsi.Lun        = scsiAddress.Lun;
                }

                if (device.BusType != StorageBusType.Spaces
                 && refreshSmartData
                 && ShouldExecuteStandardPropertyOperation(device, StorageProbeOperation.SmartVersion)
                 && ioControl.TryGetSmartVersion(handle, out var smartVersionInfo))
                {
                    RecordStandardPropertyOperationSuccess(device, StorageProbeOperation.SmartVersion);

                    device.SupportsSmart   = true;
                    device.SmartVersionRaw = smartVersionInfo.Capabilities;
                }

                if (ShouldExecuteStandardPropertyOperation(device, StorageProbeOperation.StorageDeviceNumber)
                 && ioControl.TryGetStorageDeviceNumber(handle, out var deviceNumberInfo))
                {
                    RecordStandardPropertyOperationSuccess(device, StorageProbeOperation.StorageDeviceNumber);

                    device.StorageDeviceNumber = deviceNumberInfo.DeviceNumber;
                }

                if (ShouldExecuteStandardPropertyOperation(device, StorageProbeOperation.DriveGeometryEx)
                 && ioControl.TryGetDriveGeometryEx(handle, out var geometryInfo))
                {
                    RecordStandardPropertyOperationSuccess(device, StorageProbeOperation.DriveGeometryEx);

                    device.DiskSizeBytes = geometryInfo.DiskSize;
                }

                if (device.BusType != StorageBusType.Spaces
                 && refreshSmartData
                 && ShouldExecuteStandardPropertyOperation(device, StorageProbeOperation.PredictFailure)
                 && ioControl.TryGetPredictFailure(handle, out var predictFailureInfo))
                {
                    RecordStandardPropertyOperationSuccess(device, StorageProbeOperation.PredictFailure);

                    device.PredictsFailure          = predictFailureInfo.PredictsFailure;
                    device.PredictFailureVendorData = predictFailureInfo.VendorSpecificData ?? [];
                }

                if (device.BusType != StorageBusType.Spaces
                 && ShouldExecuteStandardPropertyOperation(device, StorageProbeOperation.SffDiskDeviceProtocol)
                 && ioControl.TryGetSffDiskDeviceProtocol(handle, out var protocolType))
                {
                    RecordStandardPropertyOperationSuccess(device, StorageProbeOperation.SffDiskDeviceProtocol);

                    device.SdProtocolType = protocolType;

                    if (protocolType == StorageProtocolType.MultiMediaCard)
                    {
                        device.SdProtocolName = StorageTextConstants.Mmc;

                        if (device.TransportKind == StorageTransportKind.Sd)
                        {
                            device.TransportKind = StorageTransportKind.Mmc;
                        }
                    }
                    else if (protocolType == StorageProtocolType.SecureDigital)
                    {
                        device.SdProtocolName = StorageTextConstants.Sd;
                    }
                }
            }
        }

        internal static bool ShouldSkipStandardPropertyProbing(StorageDevice device)
        {
            StorageProbePlan plan = device?.ProbePlan;

            if (plan == null || !plan.IsInitialized || !plan.IsStandardPropertyCompatibleWith(device))
            {
                return false;
            }

            if (plan.SuccessfulOperations == null || plan.SuccessfulOperations.Count == 0)
            {
                return true;
            }

            foreach (var operation in plan.SuccessfulOperations)
            {
                if (StorageProbePlan.IsStandardPropertyOperation(operation))
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool ShouldExecuteStandardPropertyOperation(StorageDevice device, StorageProbeOperation operation)
        {
            StorageProbePlan plan = device?.ProbePlan;

            if (plan == null || !plan.IsInitialized)
            {
                return true;
            }

            if (!plan.IsStandardPropertyCompatibleWith(device))
            {
                return true;
            }

            return plan.Contains(operation);
        }

        internal static void RecordStandardPropertyOperationSuccess(StorageDevice device, StorageProbeOperation operation)
        {
            if (device == null)
            {
                return;
            }

            if (device.ProbePlan == null)
            {
                device.ProbePlan = new StorageProbePlan();
            }

            if (!device.ProbePlan.IsInitialized)
            {
                device.ProbePlan.RecordSuccess(operation);
            }
        }

        /// <summary>
        /// Applies device filters after the storage bus type has been read.
        /// </summary>
        /// <param name="device">The disk to classify.</param>
        internal static void ApplyDeviceFilters(StorageDevice device)
        {
            if (device.BusType == StorageBusType.Spaces)
            {
                return;
            }

            string display = device.DisplayName ?? string.Empty;

            if (display.StartsWith(StorageDetectionFilter.Drobo5D, StringComparison.OrdinalIgnoreCase))
            {
                device.IsFiltered   = true;
                device.FilterReason = "Known SMART-incompatible USB bridge.";
                return;
            }

            if (display.StartsWith(StorageDetectionFilter.VirtualDisk, StringComparison.OrdinalIgnoreCase))
            {
                device.IsFiltered        = true;
                device.FilterReason      = "Virtual disk filtered.";
                device.Controller.Family = StorageControllerFamily.VirtualDisk;
                device.TransportKind     = StorageTransportKind.Virtual;
            }
        }

        #endregion

        #region Private

        private static StorageDevice CreateBaseDevice(PnpDiskNode node)
        {
            StorageDevice device = new StorageDevice();
            device.DevicePath            = node.DevicePath ?? string.Empty;
            device.AlternateDevicePath   = node.DevicePath ?? string.Empty;
            device.DeviceInstanceID      = node.DeviceInstanceID ?? string.Empty;
            device.ParentInstanceID      = node.ParentInstanceID ?? string.Empty;
            device.DisplayName           = StringUtil.FirstNonEmpty(node.FriendlyName, node.DeviceDescription, node.DevicePath, StorageTextConstants.UnknownDisk);
            device.DeviceDescription     = node.DeviceDescription ?? string.Empty;
            device.DeviceTypeLabel       = StringUtil.FirstNonEmpty(node.DeviceDescription, StorageTextConstants.DiskDrive);
            device.Controller.Name       = StringUtil.FirstNonEmpty(node.ParentDisplayName, StorageTextConstants.DriveController);
            device.Controller.HardwareID = StringUtil.FirstNonEmpty(node.ParentHardwareID, node.HardwareID, string.Empty);
            device.Controller.Identifier = node.ControllerIdentifier ?? string.Empty;
            device.IsUsbConnected        = node.IsUsbConnected;

            //The Spaceport disk instance ID is available before the descriptor is read.
            //Keep its virtual classification if that descriptor temporarily fails.
            if (device.DeviceInstanceID.StartsWith(WindowsStorageSpaceVolumeReader.StorageSpaceInstancePrefix, StringComparison.OrdinalIgnoreCase)
             && Guid.TryParse(device.DeviceInstanceID.Substring(WindowsStorageSpaceVolumeReader.StorageSpaceInstancePrefix.Length), out _))
            {
                device.BusType       = StorageBusType.Spaces;
                device.TransportKind = StorageTransportKind.Virtual;
            }

            VendorIDParser.TryParse(device.Controller.HardwareID, out var vendorId, out var deviceId, out var revision, out var isUsbStyle);
            device.Controller.VendorID             = vendorId;
            device.Controller.DeviceID             = deviceId;
            device.Controller.Revision             = revision;
            device.Controller.IsUsbStyleHardwareID = isUsbStyle;

            return device;
        }

        private static void MapParentControllerProperties(StorageDevice device, PnpDiskNode node)
        {
            device.Controller.Class   = node.ParentClass ?? string.Empty;
            device.Controller.Service = node.ParentService ?? string.Empty;
            device.Controller.Name    = StringUtil.FirstNonEmpty(node.ParentDisplayName, device.Controller.Name, StorageTextConstants.DriveController);

            if (string.IsNullOrWhiteSpace(device.Controller.HardwareID))
            {
                device.Controller.HardwareID = node.ParentHardwareID ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(device.Controller.Identifier))
            {
                device.Controller.Identifier = node.ControllerIdentifier ?? string.Empty;
            }
        }

        private static void ApplyControllerIdNames(StorageDevice device)
        {
            if (device == null || device.Controller == null || !device.Controller.VendorID.HasValue)
            {
                return;
            }

            if (device.Controller.IsUsbStyleHardwareID)
            {
                if (USBIDReader.TryGetVendorAndDeviceName(
                    device.Controller.VendorID.Value,
                    device.Controller.DeviceID.GetValueOrDefault(),
                    out var vendorName,
                    out var deviceName))
                {
                    if (string.IsNullOrWhiteSpace(device.Controller.VendorName) && !string.IsNullOrWhiteSpace(vendorName))
                    {
                        device.Controller.VendorName = vendorName;
                    }

                    if (string.IsNullOrWhiteSpace(device.Controller.DeviceName) && !string.IsNullOrWhiteSpace(deviceName))
                    {
                        device.Controller.DeviceName = deviceName;
                    }
                }

                return;
            }

            if (PCIIDReader.TryGetVendorAndDeviceName(
                device.Controller.VendorID.Value,
                device.Controller.DeviceID.GetValueOrDefault(),
                out var pciVendorName,
                out var pciDeviceName))
            {
                if (string.IsNullOrWhiteSpace(device.Controller.VendorName) && !string.IsNullOrWhiteSpace(pciVendorName))
                {
                    device.Controller.VendorName = pciVendorName;
                }

                if (string.IsNullOrWhiteSpace(device.Controller.DeviceName) && !string.IsNullOrWhiteSpace(pciDeviceName))
                {
                    device.Controller.DeviceName = pciDeviceName;
                }
            }
        }

        private static void ClassifyController(StorageDevice device)
        {
            string service = device.Controller.Service ?? string.Empty;
            string controllerClass = device.Controller.Class ?? string.Empty;

            if (ControllerServiceProbeRules.IsMegaRaidController(device))
            {
                device.TransportKind     = StorageTransportKind.Raid;
                device.Controller.Family = StorageControllerFamily.MegaRaid;
                device.Controller.Kind   = ControllerKindNames.MegaRaid;

                if (string.IsNullOrWhiteSpace(device.Controller.Class))
                {
                    device.Controller.Class = ControllerClassNames.ScsiAdapter;
                }

                return;
            }

            if (ControllerServiceProbeRules.IsHighPointRocketRaidController(device))
            {
                device.TransportKind     = StorageTransportKind.Raid;
                device.Controller.Family = StorageControllerFamily.RocketRaid;
                device.Controller.Kind   = ControllerKindNames.RocketRaid;

                if (string.IsNullOrWhiteSpace(device.Controller.Class))
                {
                    device.Controller.Class = ControllerClassNames.ScsiAdapter;
                }

                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.NvmeControllerServices))
            {
                device.TransportKind     = StorageTransportKind.Nvme;
                device.Controller.Family = StorageControllerFamily.StorNvme;
                device.Controller.Kind   = ControllerKindNames.NvmePci;

                if (string.IsNullOrWhiteSpace(device.Controller.Class))
                {
                    device.Controller.Class = ControllerClassNames.ScsiAdapter;
                }

                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.IntelRstControllerServices))
            {
                device.TransportKind     = StorageTransportKind.Raid;
                device.Controller.Family = StorageControllerFamily.IntelRst;
                device.Controller.Kind   = ControllerKindNames.Raid;
                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceNames.IaVroc))
            {
                device.TransportKind     = StorageTransportKind.Raid;
                device.Controller.Family = StorageControllerFamily.IntelVroc;
                device.Controller.Kind   = ControllerKindNames.Raid;
                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.UsbMassStorageServices))
            {
                device.TransportKind = StorageTransportKind.Usb;

                device.Controller.Family = service.Equals(ControllerServiceNames.UaspStor, StringComparison.OrdinalIgnoreCase)
                    ? StorageControllerFamily.UaspStor
                    : (service.Equals(ControllerServiceNames.AsusStpt, StringComparison.OrdinalIgnoreCase)
                        ? StorageControllerFamily.AsusBridge
                        : StorageControllerFamily.UsbStor);

                if (string.IsNullOrWhiteSpace(device.Controller.Class))
                {
                    device.Controller.Class = ControllerClassNames.Usb;
                }

                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.SdControllerServices))
            {
                device.TransportKind     = StorageTransportKind.Sd;
                device.Controller.Family = StorageControllerFamily.RealtekSd;
                return;
            }

            if (StringUtil.StartsWithAny(service, ControllerServiceGroups.SasServicePrefixes) || StringUtil.EqualsAny(service, ControllerServiceNames.MegaSas))
            {
                device.TransportKind = StorageTransportKind.Raid;

                device.Controller.Family = service.Equals(ControllerServiceNames.MegaSas, StringComparison.OrdinalIgnoreCase)
                    ? StorageControllerFamily.MegaRaid
                    : StorageControllerFamily.LsiSas;

                device.Controller.Kind = ControllerKindNames.Raid;
                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.AhciControllerServices))
            {
                device.TransportKind     = StorageTransportKind.Ahci;
                device.Controller.Family = StorageControllerFamily.Ahci;
                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.AmdSataControllerServices))
            {
                device.TransportKind     = StorageTransportKind.Ahci;
                device.Controller.Family = StorageControllerFamily.AmdSata;
                return;
            }

            if (StringUtil.EqualsAny(service, ControllerServiceGroups.AmdRaidControllerServices))
            {
                device.TransportKind     = StorageTransportKind.Raid;
                device.Controller.Family = StorageControllerFamily.AmdRaid;
                device.Controller.Kind   = ControllerKindNames.AmdRaid;
                return;
            }

            if (controllerClass.Equals(ControllerClassNames.Usb, StringComparison.OrdinalIgnoreCase))
            {
                device.TransportKind     = StorageTransportKind.Usb;
                device.Controller.Family = StorageControllerFamily.Generic;
                return;
            }

            if (controllerClass.Equals(ControllerClassNames.Sas, StringComparison.OrdinalIgnoreCase))
            {
                device.TransportKind     = StorageTransportKind.Sas;
                device.Controller.Family = StorageControllerFamily.LsiSas;
                return;
            }

            if (controllerClass.Equals(ControllerClassNames.Raid, StringComparison.OrdinalIgnoreCase))
            {
                device.TransportKind     = StorageTransportKind.Raid;
                device.Controller.Family = StorageControllerFamily.Generic;
                device.Controller.Kind   = ControllerKindNames.Raid;
                return;
            }

            if (controllerClass.Equals(ControllerClassNames.ScsiAdapter, StringComparison.OrdinalIgnoreCase))
            {
                device.TransportKind     = StorageTransportKind.Scsi;
                device.Controller.Family = StorageControllerFamily.Generic;
            }
        }

        #endregion
    }
}
