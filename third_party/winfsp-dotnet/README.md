# WinFsp .NET binding

Copy of `src/dotnet` from [WinFsp](https://github.com/winfsp/winfsp) (commit `ada6de1`, WinFsp 2.2).

One change (marked `LanDrive:` in `Interop.cs`): the version check reads the assembly version instead of the
file at `Assembly.Location`, which is empty in a single-file exe. The project sets `Product` to `WinFsp` and the
version to 2.0.0, because the binding derives the driver DLL name and the required version from them.

WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos.
GPLv3 with the FLOSS exception, see `License.txt`.

The binding is compiled into `LanDrive.WinFsp.dll`; the driver itself (`winfsp-x64.dll`, the kernel driver and
the network provider) comes from the WinFsp installer, which the LanDrive setup installs.
