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
using DiskInfoToolkit.Models;
using DiskInfoToolkit.Monitoring;
using DiskInfoToolkit.Probes;
using Microsoft.Win32.SafeHandles;
using System.Text;

namespace DiskInfoToolkit.Tests.Probes
{
    [TestClass]
    public class AmdRaidNvmeProbeTest
    {
        #region Public

        [TestMethod]
        public void ParseConfigSnapshotExtractsNvmeMembersAndIgnoresHeaderAndVstor()
        {
            bool ok = AmdRcConfigProtocol.TryParseConfigSnapshot(BuildSnapshotBuffer(), out uint configSeq, out var entries);

            Assert.IsTrue(ok);
            Assert.AreEqual(0x15U, configSeq);
            Assert.AreEqual(3, entries.Count);
            Assert.AreEqual(0x66DA8A6C370A683BUL, entries[0].DiskGuid);
            Assert.AreEqual("Samsung SSD 980 PRO 1TB", entries[0].Model);
            Assert.AreEqual("S5GXNF0R342837M", entries[0].Serial);
            Assert.IsTrue(entries[0].IsNvme);
            Assert.AreEqual(0x0519948A61ECB914UL, entries[1].DiskGuid);
            Assert.AreEqual("S5GXNF0TA31422D", entries[1].Serial);
            Assert.IsTrue(entries[1].IsNvme);
            Assert.IsFalse(entries[2].IsNvme);
            Assert.AreEqual("SATA", entries[2].BusType);
        }

        [TestMethod]
        public void LooksLikeValidNvmeSmartLogRejectsAtaAndInvalidPayloads()
        {
            Assert.IsFalse(AmdRcConfigProtocol.LooksLikeValidNvmeSmartLog(null));
            Assert.IsFalse(AmdRcConfigProtocol.LooksLikeValidNvmeSmartLog(new byte[512]));
            Assert.IsTrue(AmdRcConfigProtocol.LooksLikeValidNvmeSmartLog(BuildNvmeSmartLog(341, 100, 10, 2, 2126, 6857)));

            var ataSmart = new byte[512];
            ataSmart[0] = 0x10;
            ataSmart[5] = 0x01;
            Assert.IsFalse(AmdRcConfigProtocol.LooksLikeValidNvmeSmartLog(ataSmart));
            Assert.IsFalse(AmdRcConfigProtocol.LooksLikeValidNvmeSmartLog(BuildNvmeSmartLog(120, 100, 10, 2, 10, 10)));
            Assert.IsFalse(AmdRcConfigProtocol.LooksLikeValidNvmeSmartLog(BuildNvmeSmartLog(310, 120, 10, 2, 10, 10)));
        }

        [TestMethod]
        public void EnumeratorAndProbeDetectMembersReadSmartAndSupportCachedRefresh()
        {
            var fakeIo = new FakeAmdRcConfigIoControl();
            AmdRaidNvmeMemberEnumerator.Enumerate(new List<StorageDevice> { CreateAmdRaidArrayDevice() }, fakeIo, out var members);

            Assert.AreEqual(2, members.Count);
            Assert.AreEqual(@"\\.\RCConfig0", members[0].DevicePath);
            Assert.AreEqual("AMD-RAID\\DISK\\66DA8A6C370A683B", members[0].DeviceInstanceID);
            Assert.AreEqual("AMD-RAID\\DISK\\0519948A61ECB914", members[1].DeviceInstanceID);
            Assert.AreNotEqual(members[0].Scsi.TargetID, members[1].Scsi.TargetID);

            StorageProbeDispatcher.Probe(members[0], fakeIo);
            StorageProbeDispatcher.Probe(members[1], fakeIo);

            Assert.IsTrue(members[0].SupportsSmart);
            Assert.AreEqual(68, members[0].Temperature);
            Assert.AreEqual(98, members[0].Health);
            Assert.AreEqual(6857UL, members[0].PowerOnHours);
            Assert.IsTrue(members[0].ProbePlan.Contains(StorageProbeOperation.AmdRaidNvme));

            Assert.IsTrue(members[1].SupportsSmart);
            Assert.AreEqual(62, members[1].Temperature);
            Assert.AreEqual(96, members[1].Health);
            Assert.AreEqual(4672UL, members[1].PowerOnHours);

            fakeIo.Drive0TempKelvin = 344; //71 C
            int readsBefore = fakeIo.SmartReadCount;
            var cloned = StorageDeviceCloneHelper.Clone(members[0]);
            StorageProbeDispatcher.Probe(cloned, fakeIo, true);

            Assert.AreEqual(readsBefore + 1, fakeIo.SmartReadCount);
            Assert.AreEqual(71, cloned.Temperature);
        }

        [TestMethod]
        public void EnumeratorSkipsMemberAlreadyPresentWithMatchingSerial()
        {
            var fakeIo = new FakeAmdRcConfigIoControl();
            var devices = new List<StorageDevice>
            {
                CreateAmdRaidArrayDevice(),
                new StorageDevice { DevicePath = @"\\.\PhysicalDrive5", SerialNumber = "S5GXNF0R342837M" }
            };

            AmdRaidNvmeMemberEnumerator.Enumerate(devices, fakeIo, out var members);
            Assert.AreEqual(1, members.Count);
            Assert.AreEqual("S5GXNF0TA31422D", members[0].SerialNumber);
        }

        #endregion

        #region Private

        private static StorageDevice CreateAmdRaidArrayDevice()
        {
            var device = new StorageDevice
            {
                DevicePath = @"\\?\scsi#disk&ven_amd-raid&prod_array_1_#test",
                DeviceInstanceID = @"SCSI\DISK&VEN_AMD-RAID&PROD_ARRAY_1_\TEST",
                DisplayName = "AMD-RAID Array 1  SCSI Disk Device",
                ProductName = "Array 1",
                BusType = StorageBusType.RAID,
                TransportKind = StorageTransportKind.Raid,
                ProbeStrategy = ProbeStrategy.RaidProbe
            };
            device.Controller.Service = ControllerServiceNames.RcRaid;
            device.Controller.Family = StorageControllerFamily.AmdRaid;
            device.Scsi.PortNumber = 2;
            return device;
        }

        private static byte[] BuildSnapshotBuffer()
        {
            const int physOffset = 0x200, busOffset = 0x600;
            int totalLength = busOffset + 4 * 0x88;
            var buffer = new byte[totalLength];

            Write(buffer, 0x24, (uint)physOffset);
            Write(buffer, 0x28, 4U);
            Write(buffer, 0x34, 0x15U);
            Write(buffer, 0x40, (uint)busOffset);
            Write(buffer, 0x44, 4U * 0x88U);
            Write(buffer, 0x48, (uint)totalLength);

            WritePhys(buffer, physOffset + 0 * 0x100, 1UL, 0x0001FFFFU, 0, "", "", "");
            WritePhys(buffer, physOffset + 1 * 0x100, 0x66DA8A6C370A683BUL, 0x00010000U, 0x74700000UL, "2B2QGXA7", "Samsung SSD 980 PRO 1TB", "S5GXNF0R342837M");
            WritePhys(buffer, physOffset + 2 * 0x100, 0x0519948A61ECB914UL, 0x00010001U, 0x74700000UL, "5B2QGXA7", "Samsung SSD 980 PRO 1TB", "S5GXNF0TA31422D");
            WritePhys(buffer, physOffset + 3 * 0x100, 0x1122334455667788UL, 0x00010002U, 0x10000000UL, "S1", "SATA Disk", "SATASERIAL");

            WriteBus(buffer, busOffset + 0 * 0x88, 0x00010000U, "VSTOR");
            WriteBus(buffer, busOffset + 1 * 0x88, 0x00012A00U, "NVME");
            WriteBus(buffer, busOffset + 2 * 0x88, 0x00012A01U, "NVME");
            WriteBus(buffer, busOffset + 3 * 0x88, 0x00010102U, "SATA");
            return buffer;
        }

        private static void WritePhys(byte[] b, int o, ulong guid, uint meta, ulong sectors, string fw, string model, string serial)
        {
            Write(b, o, 0x25BCU);
            Write(b, o + 0x04, guid);
            Write(b, o + 0x0C, meta);
            Write(b, o + 0x1C, sectors);
            WriteAscii(b, o + 0x80, 8, fw);
            WriteAscii(b, o + 0x88, 40, model);
            WriteAscii(b, o + 0xB0, 20, serial);
        }

        private static void WriteBus(byte[] b, int o, uint meta, string busType)
        {
            Write(b, o, 0x25BEU);
            Write(b, o + 0x0C, meta);
            WriteAscii(b, o + 0x20, 16, busType);
        }

        private static byte[] BuildNvmeSmartLog(ushort tempKelvin, byte spare, byte threshold, byte pctUsed, ulong cycles, ulong hours)
        {
            var log = new byte[512];
            Buffer.BlockCopy(BitConverter.GetBytes(tempKelvin), 0, log, 1, sizeof(ushort));
            log[3] = spare;
            log[4] = threshold;
            log[5] = pctUsed;
            Write(log, 0x70, cycles);
            Write(log, 0x80, hours);
            return log;
        }

        private static void Write(byte[] b, int o, uint v) => Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, o, sizeof(uint));
        private static void Write(byte[] b, int o, ulong v) => Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, o, sizeof(ulong));
        private static void WriteAscii(byte[] b, int o, int maxLen, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text ?? string.Empty);
            Buffer.BlockCopy(bytes, 0, b, o, Math.Min(bytes.Length, maxLen));
        }

        private sealed class FakeAmdRcConfigIoControl : IStorageIoControl, IRawDeviceOffsetIo
        {
            private const uint SessionId = 0x20002;
            private uint _pendingCommand;
            private ulong _selectedGuid;

            public ushort Drive0TempKelvin { get; set; } = 341;
            public ushort Drive1TempKelvin { get; set; } = 335;
            public int SmartReadCount { get; private set; }

            public SafeFileHandle OpenDevice(string path, uint desiredAccess, uint shareMode, uint creationDisposition, uint flagsAndAttributes) =>
                new SafeFileHandle(string.Equals(path, @"\\.\RCConfig0", StringComparison.OrdinalIgnoreCase) ? new IntPtr(1) : IntPtr.Zero, false);

            public bool ReadAtOffset(SafeFileHandle handle, ulong offset, byte[] buffer, out int bytesRead)
            {
                bytesRead = 0;
                Array.Clear(buffer, 0, buffer.Length);

                if (offset == 0 && buffer.Length >= 1024)
                {
                    Write(buffer, 0, SessionId);
                    bytesRead = buffer.Length;
                    return true;
                }

                if (offset != ((ulong)SessionId) << 9)
                {
                    return false;
                }

                byte[] payload = _pendingCommand == 0x1000
                    ? BuildSnapshotBuffer()
                    : _pendingCommand == 0x1014
                        ? (_selectedGuid == 0x0519948A61ECB914UL
                            ? BuildNvmeSmartLog(Drive1TempKelvin, 100, 10, 4, 1451, 4672)
                            : BuildNvmeSmartLog(Drive0TempKelvin, 100, 10, 2, 2126, 6857))
                        : null;

                if (payload == null)
                {
                    return false;
                }

                if (_pendingCommand == 0x1014)
                {
                    ++SmartReadCount;
                }

                Buffer.BlockCopy(payload, 0, buffer, 0, payload.Length);
                bytesRead = buffer.Length;
                _pendingCommand = 0;
                return true;
            }

            public bool WriteAtOffset(SafeFileHandle handle, ulong offset, byte[] buffer, out int bytesWritten)
            {
                bytesWritten = 0;
                if (offset != ((ulong)SessionId) << 9 || buffer == null || buffer.Length < 0x34)
                {
                    return false;
                }

                uint subCommand = BitConverter.ToUInt32(buffer, 0x20);
                if (subCommand == 0x4010)
                {
                    _selectedGuid = BitConverter.ToUInt64(buffer, 0x28);
                }
                else if (subCommand == 0x1000 || subCommand == 0x1014)
                {
                    _pendingCommand = subCommand;
                }
                else
                {
                    return false;
                }

                bytesWritten = buffer.Length;
                return true;
            }

            public bool SendRawIoControl(SafeFileHandle h, uint c, byte[] i, byte[] o, out int r) { r = 0; return false; }
            public bool TryGetStorageDeviceDescriptor(SafeFileHandle h, out StorageDeviceDescriptorInfo d) { d = null; return false; }
            public bool TryGetStorageAdapterDescriptor(SafeFileHandle h, out StorageAdapterDescriptorInfo d) { d = null; return false; }
            public bool TryGetDriveLayout(SafeFileHandle h, out byte[] l) { l = null; return false; }
            public bool TryGetScsiAddress(SafeFileHandle h, out ScsiAddressInfo a) { a = null; return false; }
            public bool TryGetStorageDeviceNumber(SafeFileHandle h, out StorageDeviceNumberInfo i) { i = null; return false; }
            public bool TryGetDriveGeometryEx(SafeFileHandle h, out DiskGeometryInfo i) { i = null; return false; }
            public bool TryGetPredictFailure(SafeFileHandle h, out PredictFailureInfo i) { i = null; return false; }
            public bool TryGetSffDiskDeviceProtocol(SafeFileHandle h, out StorageProtocolType t) { t = default; return false; }
            public bool TryGetSmartVersion(SafeFileHandle h, out SmartVersionInfo i) { i = null; return false; }
            public bool TryScsiPassThrough(SafeFileHandle h, byte[] req, byte[] res, out int r) { r = 0; return false; }
            public bool TryScsiMiniport(SafeFileHandle h, byte[] req, byte[] res, out int r) { r = 0; return false; }
            public bool TryAtaPassThrough(SafeFileHandle h, byte[] req, byte[] res, out int r) { r = 0; return false; }
            public bool TryIdePassThrough(SafeFileHandle h, byte[] req, byte[] res, out int r) { r = 0; return false; }
            public bool TrySmartReceiveDriveData(SafeFileHandle h, byte[] req, byte[] res, out int r) { r = 0; return false; }
            public bool TrySmartSendDriveCommand(SafeFileHandle h, byte[] req, byte[] res, out int r) { r = 0; return false; }
            public bool TryIntelNvmePassThrough(SafeFileHandle h, byte[] req, byte[] res, out int r) { r = 0; return false; }
        }

        #endregion
    }
}
