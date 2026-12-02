/*
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 *
 * Copyright (c) 2026 Florian K.
 */

using Microsoft.Win32.SafeHandles;

namespace DiskInfoToolkit.Core
{
    /// <summary>
    /// Provides offset-based raw file read and write operations on an open Windows device handle.
    /// </summary>
    internal interface IRawDeviceOffsetIo
    {
        #region Methods

        bool ReadAtOffset(SafeFileHandle handle, ulong offset, byte[] buffer, out int bytesRead);

        bool WriteAtOffset(SafeFileHandle handle, ulong offset, byte[] buffer, out int bytesWritten);

        #endregion
    }
}
