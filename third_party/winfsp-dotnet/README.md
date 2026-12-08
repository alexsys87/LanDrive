# WinFsp .NET binding

Unmodified copy of `src/dotnet` from [WinFsp](https://github.com/winfsp/winfsp) (commit `ada6de1`, WinFsp 2.2).

WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos.
GPLv3 with the FLOSS exception, see `License.txt`.

The binding is compiled into `LanDrive.WinFsp.dll`; the driver itself (`winfsp-x64.dll`, the kernel driver and
the network provider) comes from the WinFsp installer, which the LanDrive setup installs.
