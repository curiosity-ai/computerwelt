#!/usr/bin/env bash
# Builds Computerwelt.Unkernel.Image.dll, the bundled kernel's code compiled
# ahead of time (src/Computerwelt.Unkernel/KernelImage.cs), and
# Computerwelt.Unkernel.Image.Smp.dll, the SMP kernel's (the bundle's patch
# applied, another module), which Computerwelt.Unkernel packs next to itself.
#
#   build/build-image.sh [--no-build] [--configuration Release]
#
# 1. The image builder boots the kernel Computerwelt.Unkernel embeds, runs a
#    training workload, and writes the functions it compiled as an IL
#    assembly (artifacts/image/il/).
# 2. crossgen2 (ReadyToRun) compiles that assembly to machine code for this
#    machine's runtime identifier (artifacts/image/). On another OS or
#    architecture the runtime ignores the machine code and compiles the IL.
#
# The image is valid only with the Computerwelt.WebAssembly it was built
# against (KernelImage refuses any other build), so it is built after the
# solution and packed from the same binaries: --no-build uses them as they
# are. crossgen2 comes from the NuGet package the builder's restore downloads.
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
config=Release
build=1
while [ $# -gt 0 ]; do
	case "$1" in
		--no-build) build=0 ;;
		-c|--configuration) config="$2"; shift ;;
		*) echo "unknown argument: $1" >&2; exit 2 ;;
	esac
	shift
done

tool="$repo/build/Computerwelt.Unkernel.ImageBuilder"
engine="$repo/src/Computerwelt.WebAssembly/bin/$config/net11.0/Computerwelt.WebAssembly.dll"

if [ "$build" = 1 ]; then
	dotnet build -c "$config" "$tool"
fi


rid="$(dotnet msbuild "$tool" -getProperty:NETCoreSdkRuntimeIdentifier)"
version="$(dotnet msbuild "$tool" -getProperty:BundledNETCoreAppPackageVersion)"
packages="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
crossgen="$packages/microsoft.netcore.app.crossgen2.${rid,,}/$version/tools/crossgen2"
[ -x "$crossgen" ] || crossgen="$crossgen.dll"
framework="$(dotnet --list-runtimes | awk -v v="$version" '$1 == "Microsoft.NETCore.App" && $2 == v { gsub(/[\[\]]/, "", $3); print $3 "/" $2 }')"
if [ -z "$framework" ] || [ ! -d "$framework" ]; then
	echo "build-image: no Microsoft.NETCore.App $version runtime to compile against" >&2
	exit 1
fi
case "$rid" in
	linux-*) os=linux ;;
	osx-*) os=osx ;;
	win-*) os=windows ;;
	*) echo "build-image: unknown runtime identifier $rid" >&2; exit 1 ;;
esac
arch="${rid##*-}"

run_crossgen() {
	if [[ "$crossgen" == *.dll ]]; then dotnet "$crossgen" "$@"; else "$crossgen" "$@"; fi
}
for image in Computerwelt.Unkernel.Image Computerwelt.Unkernel.Image.Smp; do
	il="$repo/artifacts/image/il/$image.dll"
	out="$repo/artifacts/image/$image.dll"
	smp=()
	[ "$image" = Computerwelt.Unkernel.Image.Smp ] && smp=(--smp)
	dotnet "$tool/bin/$config/net11.0/Computerwelt.Unkernel.ImageBuilder.dll" "$il" "${smp[@]}"
	# The engine in the image's version bubble (--inputbubble, --inputbubbleref): its field offsets
	# become constants and its small accessors inline, where outside the bubble every engine field
	# was read through an indirection cell and every accessor was a call (the kernel's own functions
	# ran 4-8x V8's until the runtime's Tier1 replaced them; boot 15 % and kbench fp 20 % faster
	# with it). crossgen2 calls --inputbubbleref unsupported: the condition it guards, the image
	# running against a different engine build, is what KernelImage refuses already (the engine's
	# MVID). IMAGE_CROSSGEN_ARGS replaces these arguments.
	bubble=(--inputbubble "--inputbubbleref:$engine")
	# shellcheck disable=SC2086
	run_crossgen "$il" -o "$out.tmp" -r "$framework/*.dll" -r "$engine" --targetos "$os" --targetarch "$arch" -O ${IMAGE_CROSSGEN_ARGS-${bubble[*]}}
	mv "$out.tmp" "$out"
	ls -la "$il" "$out"
done
