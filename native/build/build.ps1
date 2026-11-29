# Builds out\bin\libspandsp.dll (x64) plus libtiff tools, from pinned sources.
# Requires: VS 2022 Build Tools (C++ workload), CMake >= 3.24, git.
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot\.."
$out  = "$root\out"
$gen  = @('-G', 'Visual Studio 17 2022', '-A', 'x64')

# Native tools write warnings to stderr. Under Windows PowerShell 5.1 with ErrorActionPreference=Stop, redirected
# stderr becomes a terminating error, so run them with Continue, pass their output through, and check exit codes.
function Invoke-Native([string]$exe) {
  $ErrorActionPreference = 'Continue'
  & $exe @args 2>&1 | ForEach-Object { "$_" }
  if ($LASTEXITCODE) { throw "$exe $args failed ($LASTEXITCODE)" }
}
function Invoke-CMake { Invoke-Native cmake @args }

# Pinned sources (cloned next to this folder)
$pins = @{ spandsp = '8f1e1646bdec99eac5fd2cd92c35563f736b9b89'; libtiff = 'v4.7.2'; 'libjpeg-turbo' = '3.2.1' }
$urls = @{ spandsp = 'https://github.com/freeswitch/spandsp.git'; libtiff = 'https://gitlab.com/libtiff/libtiff.git'; 'libjpeg-turbo' = 'https://github.com/libjpeg-turbo/libjpeg-turbo.git' }
foreach ($n in $pins.Keys) {
  if (-not (Test-Path "$root\$n")) { Invoke-Native git clone -q $urls[$n] "$root\$n" }
  Invoke-Native git -C "$root\$n" -c advice.detachedHead=false checkout -q $pins[$n]
}

# libjpeg-turbo: static, no SIMD (avoids a NASM dependency; fax JPEG use is rare)
Invoke-CMake -S "$root\libjpeg-turbo" -B "$out\obj\jpeg" @gen -DENABLE_SHARED=OFF -DENABLE_STATIC=ON -DWITH_SIMD=OFF `
  -DWITH_TURBOJPEG=OFF -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded -DCMAKE_POLICY_DEFAULT_CMP0091=NEW -DCMAKE_INSTALL_PREFIX="$out\deps"
Invoke-CMake --build "$out\obj\jpeg" --config Release --target install

# libtiff: static, only what fax needs (CCITT G3/G4 is built in); tools kept for tiffcp/tiffcmp/tiffinfo
Invoke-CMake -S "$root\libtiff" -B "$out\obj\tiff" @gen -DBUILD_SHARED_LIBS=OFF -Dtiff-docs=OFF -Dtiff-tests=OFF `
  -Dtiff-contrib=OFF -Dtiff-tools=ON -Dzlib=OFF -Dlibdeflate=OFF -Dpixarlog=OFF -Djpeg=OFF -Dold-jpeg=OFF -Djbig=OFF `
  -Dlerc=OFF -Dlzma=OFF -Dzstd=OFF -Dwebp=OFF -Dcxx=OFF -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded `
  -DCMAKE_POLICY_DEFAULT_CMP0091=NEW -DCMAKE_INSTALL_PREFIX="$out\deps"
Invoke-CMake --build "$out\obj\tiff" --config Release --target install

# spandsp
Invoke-CMake -S "$PSScriptRoot" -B "$out\obj\spandsp" @gen -DCMAKE_INSTALL_PREFIX="$out"
Invoke-CMake --build "$out\obj\spandsp" --config Release --target install
Write-Host "Built $out\bin\libspandsp.dll"
