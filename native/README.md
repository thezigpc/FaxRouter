# FaxRouter native: SpanDSP x64 + .NET T.38 wrapper

## Pinned sources
| Repo | Ref |
|---|---|
| freeswitch/spandsp | `8f1e1646bdec99eac5fd2cd92c35563f736b9b89` (3.1.1, 2026-07-31), unmodified |
| libtiff | `v4.7.2` (static, CCITT only) |
| libjpeg-turbo | `3.2.1` (static, no SIMD) |

## Build (Windows x64)
Prerequisites: VS 2022 Build Tools (C++ workload), CMake 3.24+, .NET 10 SDK, git.

```powershell
.\build\build.ps1                       # -> out\bin\libspandsp.dll (self-contained: imports only KERNEL32, WS2_32)
cd dotnet\T38Loopback
$env:TIFFCP = "$PWD\..\..\out\deps\bin\tiffcp.exe"   # optional, enables pixel comparison
dotnet run -c Release -- [--g4] [--log]
```

`build\CMakeLists.txt` replaces spandsp's autotools/MSVC projects: it generates `spandsp.h` and the
DSP tables, and links libtiff and libjpeg statically. V.32bis, V.34, T.43, TIFF-FX and SSL fax are off.

**MSVC byte-order fix (in our config.h, upstream untouched):** `spandsp/unaligned.h` routes MSVC into its
GCC branch, which tests `__BYTE_ORDER__ == __ORDER_BIG_ENDIAN__`. MSVC defines neither, so the test is
`0 == 0` and the big-endian path is used on little-endian x64: `get_net_unaligned_uint32()` skips its byte
swap and every T.4/T.6 row is shifted 8 px with its last byte lost. We define the GCC byte-order macros
(little-endian) and map `__builtin_bswap*` to the MSVC `_byteswap_*` intrinsics.

`T38Loopback --codec` checks spandsp's T.4 encoder against its decoder directly; the default run checks a
full T.38 session and compares the pages pixel by pixel (`--g4`, `--1d`, `--2d`, `--t6`, `--noecm`, `--log`).

## Licences
FaxRouter's own code is MIT (see `/LICENSE`). That does not cover libspandsp.dll: it is built from
upstream SpanDSP and is LGPL-2.1 (ship it as a separate, replaceable DLL, with source). libtiff (libtiff licence)
and libjpeg-turbo (IJG/BSD-3) are linked into it and need their notices shipped too.
