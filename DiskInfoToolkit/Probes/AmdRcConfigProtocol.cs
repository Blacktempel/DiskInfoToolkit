/*
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 *
 * Copyright (c) 2026 Florian K.
 */

using DiskInfoToolkit.Constants;
using DiskInfoToolkit.Core;
using DiskInfoToolkit.Utilities;
using Microsoft.Win32.SafeHandles;
using System.Globalization;
using System.Text;

namespace DiskInfoToolkit.Probes
{
    /// <summary>
    /// Implements session-based communication with the AMD-RAID <c>\\.\RCConfigN</c> device interface.
    /// </summary>
    internal static class AmdRcConfigProtocol
    {
        #region Fields

        public const string RcConfigPathPrefix = @"\\.\RCConfig";
        public const string DeviceInstanceIdPrefix = @"AMD-RAID\DISK\";
        public const int MaxControllers = 4;
        public const int SmartLogLength = 512;

        private const int HandshakeBufferSize = 1024;
        private const int CommandBufferSize = 8192;
        private const int SelectBufferSize = 1536;
        private const int ConfigSnapshotBufferSize = 65536;
        private const int MinimumHeaderSize = 0x4C;

        private const uint SubCommandReadConfig = 0x1000;
        private const uint SubCommandReadSmart = 0x1014;
        private const uint SubCommandSelectDisk = 0x4010;
        private const uint PhysicalDiskRecordTag = 0x25BC;
        private const int PhysicalDiskRecordStride = 0x100;
        private const uint BusRecordTag = 0x25BE;
        private const int BusRecordStride = 0x88;

        #endregion

        #region Nested Types

        internal readonly struct PhysicalDiskEntry
        {
            public PhysicalDiskEntry(ulong diskGuid, uint diskMeta, ulong sectorCount, string firmware, string model, string serial, string busType)
            {
                DiskGuid = diskGuid;
                DiskMeta = diskMeta;
                SectorCount = sectorCount;
                Firmware = firmware;
                Model = model;
                Serial = serial;
                BusType = busType;
            }

            public ulong DiskGuid { get; }
            public uint DiskMeta { get; }
            public ulong SectorCount { get; }
            public string Firmware { get; }
            public string Model { get; }
            public string Serial { get; }
            public string BusType { get; }
            public bool IsNvme => string.Equals(BusType, "NVME", StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        #region Public

        public static string BuildDevicePath(int controllerIndex) => RcConfigPathPrefix + controllerIndex.ToString(CultureInfo.InvariantCulture);

        public static string BuildDeviceInstanceId(ulong diskGuid) => DeviceInstanceIdPrefix + diskGuid.ToString("X16", CultureInfo.InvariantCulture);

        public static bool TryParseDiskGuidFromDeviceInstanceId(string deviceInstanceId, out ulong diskGuid)
        {
            diskGuid = 0;
            if (string.IsNullOrWhiteSpace(deviceInstanceId) || !deviceInstanceId.StartsWith(DeviceInstanceIdPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return ulong.TryParse(deviceInstanceId.Substring(DeviceInstanceIdPrefix.Length).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out diskGuid);
        }

        public static string NormalizeSerial(string value)
        {
            return string.IsNullOrWhiteSpace(value)
                ? string.Empty
                : new string(StringUtil.TrimStorageString(value).Where(ch => !char.IsWhiteSpace(ch)).ToArray());
        }

        public static SafeFileHandle OpenSession(IStorageIoControl ioControl, IRawDeviceOffsetIo offsetIo, string devicePath, out uint sessionId)
        {
            sessionId = 0;
            if (ioControl == null || offsetIo == null || string.IsNullOrWhiteSpace(devicePath))
            {
                return null;
            }

            var handle = ioControl.OpenDevice(devicePath, IoAccess.GenericRead | IoAccess.GenericWrite, IoShare.ReadWrite, IoCreation.OpenExisting, IoFlags.Normal);
            if (handle == null || handle.IsInvalid)
            {
                return null;
            }

            var handshake = new byte[HandshakeBufferSize];
            if (!offsetIo.ReadAtOffset(handle, 0, handshake, out int bytesRead) || bytesRead < sizeof(uint) || (sessionId = BitConverter.ToUInt32(handshake, 0)) == 0)
            {
                handle.Dispose();
                return null;
            }

            return handle;
        }

        public static bool TryReadConfigSnapshot(IRawDeviceOffsetIo offsetIo, SafeFileHandle handle, uint sessionId, out uint configSequence, out List<PhysicalDiskEntry> entries)
        {
            configSequence = 0;
            entries = new List<PhysicalDiskEntry>();
            if (offsetIo == null || handle == null || handle.IsInvalid || sessionId == 0)
            {
                return false;
            }

            ulong byteOffset = ((ulong)sessionId) << 9;
            byte[] request = BuildCommand(CommandBufferSize, 1, sessionId, 0, SubCommandReadConfig);
            byte[] buffer = new byte[ConfigSnapshotBufferSize];

            if (!offsetIo.WriteAtOffset(handle, byteOffset, request, out _)
                || !offsetIo.ReadAtOffset(handle, byteOffset, buffer, out int bytesRead)
                || bytesRead < MinimumHeaderSize)
            {
                return false;
            }

            if (bytesRead < buffer.Length)
            {
                Array.Resize(ref buffer, bytesRead);
            }

            return TryParseConfigSnapshot(buffer, out configSequence, out entries);
        }

        public static bool TryParseConfigSnapshot(byte[] buffer, out uint configSequence, out List<PhysicalDiskEntry> entries)
        {
            configSequence = 0;
            entries = new List<PhysicalDiskEntry>();
            if (buffer == null || buffer.Length < MinimumHeaderSize)
            {
                return false;
            }

            uint physTableOffsetRaw = BitConverter.ToUInt32(buffer, 0x24);
            uint physEntryCountRaw = BitConverter.ToUInt32(buffer, 0x28);
            configSequence = BitConverter.ToUInt32(buffer, 0x34);
            uint busTableOffsetRaw = BitConverter.ToUInt32(buffer, 0x40);
            uint busTableLengthRaw = BitConverter.ToUInt32(buffer, 0x44);
            uint totalLengthRaw = BitConverter.ToUInt32(buffer, 0x48);

            int totalLength = totalLengthRaw >= MinimumHeaderSize && totalLengthRaw <= (uint)buffer.Length ? (int)totalLengthRaw : buffer.Length;
            if (physTableOffsetRaw < MinimumHeaderSize || physTableOffsetRaw >= (uint)totalLength)
            {
                return false;
            }

            var busTypeByIndex = ParseBusTypes(buffer, busTableOffsetRaw, busTableLengthRaw, totalLength);
            int physTableOffset = (int)physTableOffsetRaw;
            int maxEntries = (totalLength - physTableOffset) / PhysicalDiskRecordStride;
            int entryCount = physEntryCountRaw > 0 && physEntryCountRaw <= (uint)maxEntries ? (int)physEntryCountRaw : maxEntries;

            for (int i = 0; i < entryCount; ++i)
            {
                int offset = physTableOffset + i * PhysicalDiskRecordStride;
                if (BitConverter.ToUInt32(buffer, offset) != PhysicalDiskRecordTag)
                {
                    continue;
                }

                ulong diskGuid = BitConverter.ToUInt64(buffer, offset + 0x04);
                uint diskMeta = BitConverter.ToUInt32(buffer, offset + 0x0C);
                if ((diskMeta & 0xFFFFU) == 0xFFFFU || diskGuid == 0)
                {
                    continue;
                }

                string firmware = ReadAsciiField(buffer, offset + 0x80, 8);
                string model = ReadAsciiField(buffer, offset + 0x88, 40);
                string serial = ReadAsciiField(buffer, offset + 0xB0, 20);
                if (string.IsNullOrWhiteSpace(model) && string.IsNullOrWhiteSpace(serial))
                {
                    continue;
                }

                string busType = string.Empty;
                if (busTypeByIndex.TryGetValue((byte)(diskMeta & 0xFFU), out string resolved))
                {
                    busType = resolved;
                }
                else if (busTypeByIndex.Count > 0)
                {
                    continue;
                }

                entries.Add(new PhysicalDiskEntry(diskGuid, diskMeta, BitConverter.ToUInt64(buffer, offset + 0x1C), firmware, model, serial, busType));
            }

            return entries.Count > 0;
        }

        public static bool TryReadNvmeSmartLog(IRawDeviceOffsetIo offsetIo, SafeFileHandle handle, uint sessionId, uint configSequence, ulong diskGuid, uint diskMeta, out byte[] smartLogData)
        {
            smartLogData = null;
            if (offsetIo == null || handle == null || handle.IsInvalid || sessionId == 0 || diskGuid == 0)
            {
                return false;
            }

            ulong byteOffset = ((ulong)sessionId) << 9;
            byte[] selectReq = BuildCommand(SelectBufferSize, 0x1D, sessionId, configSequence, SubCommandSelectDisk, diskGuid, diskMeta);
            byte[] smartReq = BuildCommand(CommandBufferSize, 1, sessionId, configSequence, SubCommandReadSmart);
            byte[] response = new byte[CommandBufferSize];

            if (!offsetIo.WriteAtOffset(handle, byteOffset, selectReq, out _)
                || !offsetIo.WriteAtOffset(handle, byteOffset, smartReq, out _)
                || !offsetIo.ReadAtOffset(handle, byteOffset, response, out int bytesRead)
                || bytesRead < SmartLogLength)
            {
                return false;
            }

            var candidate = new byte[SmartLogLength];
            Buffer.BlockCopy(response, 0, candidate, 0, SmartLogLength);
            if (!LooksLikeValidNvmeSmartLog(candidate))
            {
                return false;
            }

            smartLogData = candidate;
            return true;
        }

        public static bool LooksLikeValidNvmeSmartLog(byte[] smartLogData)
        {
            if (smartLogData == null || smartLogData.Length < SmartLogLength || !NvmeProbeUtil.HasAnyNonZeroByte(smartLogData))
            {
                return false;
            }

            //Reject 512-byte ATA SMART revision+attribute pages (version 0x0010, first ID >= 1).
            if (smartLogData[0] == 0x10 && smartLogData[1] == 0x00 && smartLogData[4] == 0x00 && smartLogData[5] >= 1)
            {
                return false;
            }

            ushort tempKelvin = BitConverter.ToUInt16(smartLogData, 1);
            return tempKelvin >= 200 && tempKelvin <= 450 && smartLogData[3] <= 100 && smartLogData[4] <= 100;
        }

        #endregion

        #region Private

        private static byte[] BuildCommand(int size, uint headerTag, uint sessionId, uint configSequence, uint subCommand, ulong diskGuid = 0, uint diskMeta = 0)
        {
            var buf = new byte[size];
            WriteU32(buf, 0x00, headerTag);
            WriteU32(buf, 0x04, sessionId);
            WriteU32(buf, 0x08, configSequence);
            WriteU32(buf, 0x18, 2);
            WriteU32(buf, 0x1C, 1);
            WriteU32(buf, 0x20, subCommand);
            if (diskGuid != 0)
            {
                WriteU32(buf, 0x10, 1);
                WriteU32(buf, 0x24, 1);
                WriteU64(buf, 0x28, diskGuid);
                WriteU32(buf, 0x30, diskMeta);
            }

            return buf;
        }

        private static Dictionary<byte, string> ParseBusTypes(byte[] buffer, uint busOffset, uint busLength, int totalLength)
        {
            var result = new Dictionary<byte, string>();
            if (busOffset < MinimumHeaderSize || busLength < BusRecordStride || (ulong)busOffset + busLength > (ulong)totalLength)
            {
                return result;
            }

            int end = (int)busOffset + (int)busLength;
            for (int offset = (int)busOffset; offset + BusRecordStride <= end; offset += BusRecordStride)
            {
                if (BitConverter.ToUInt32(buffer, offset) != BusRecordTag)
                {
                    continue;
                }

                string busType = ReadAsciiField(buffer, offset + 0x20, 16);
                if (!string.IsNullOrWhiteSpace(busType) && !string.Equals(busType, "VSTOR", StringComparison.OrdinalIgnoreCase))
                {
                    result[(byte)(BitConverter.ToUInt32(buffer, offset + 0x0C) & 0xFFU)] = busType;
                }
            }

            return result;
        }

        private static string ReadAsciiField(byte[] buffer, int offset, int maxLength)
        {
            if (buffer == null || offset < 0 || maxLength <= 0 || offset >= buffer.Length)
            {
                return string.Empty;
            }

            int limit = Math.Min(buffer.Length - offset, maxLength);
            int length = 0;
            while (length < limit && buffer[offset + length] != 0)
            {
                ++length;
            }

            return StringUtil.TrimStorageString(Encoding.ASCII.GetString(buffer, offset, length));
        }

        private static void WriteU32(byte[] buf, int offset, uint value) => Buffer.BlockCopy(BitConverter.GetBytes(value), 0, buf, offset, sizeof(uint));

        private static void WriteU64(byte[] buf, int offset, ulong value) => Buffer.BlockCopy(BitConverter.GetBytes(value), 0, buf, offset, sizeof(ulong));

        #endregion
    }
}
