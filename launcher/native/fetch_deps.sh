#!/bin/bash
# Fetches the third-party sources forge_native.cpp is compiled with (pinned versions) into $1 (default: deps/).
set -euo pipefail
D="${1:-deps}"
mkdir -p "$D"
cd "$D"
fetch() {  # name repo ref
  [ -d "$1" ] && return 0
  git init -q "$1"
  git -C "$1" fetch -q --depth 1 "https://github.com/$2.git" "$3"
  git -C "$1" checkout -q FETCH_HEAD
}
fetch hlslcc Unity-Technologies/HLSLcc 3ea1fcd6bd0ac445bc078de0bf32f0950188577b
fetch lz4 lz4/lz4 v1.9.4
fetch astcenc ARM-software/astc-encoder 4.8.0
fetch bcdec iOrange/bcdec 80859ed3b7afb1c527a2a99d70c61457bea72d0c
fetch crunch Unity-Technologies/crunch 8708900eca8ec609d279270e72936258f81ddfb7
# HLSLcc dereferences the RDEF description of structured buffers without checking it exists: a program whose
# reflection lacks one would crash the whole app (on the phone there's no separate process to lose instead).
perl -0pi -e 's/psShader->sInfo\.GetConstantBufferFromBindingPoint\((RGROUP_\w+), psBinding->ui32BindPoint, &psBuffer\);\s*psDecl->ui32BufferStride = psBuffer->ui32TotalSizeInBytes;/if (psBinding) psShader->sInfo.GetConstantBufferFromBindingPoint($1, psBinding->ui32BindPoint, &psBuffer);\n            psDecl->ui32BufferStride = psBuffer ? psBuffer->ui32TotalSizeInBytes : 4;/g; s/switch \(psBinding->eType\)/switch (psBinding ? psBinding->eType : RTYPE_UAV_RWSTRUCTURED)/g' hlslcc/src/decode.cpp
grep -q "psBuffer ? psBuffer->ui32TotalSizeInBytes" hlslcc/src/decode.cpp || { echo "HLSLcc patch did not apply"; exit 1; }
# crunch's decoder uses glibc's <malloc.h> / malloc_usable_size; Apple has <malloc/malloc.h> / malloc_size
if ! grep -q "malloc/malloc.h" crunch/inc/crn_decomp.h; then
  perl -0pi -e 's/#else\r?\n#include <malloc.h>\r?\n#endif/#elif defined(__APPLE__)\n#include <malloc\/malloc.h>\n#define malloc_usable_size malloc_size\n#else\n#include <malloc.h>\n#endif/' crunch/inc/crn_decomp.h
  grep -q "malloc/malloc.h" crunch/inc/crn_decomp.h || { echo "crunch patch did not apply"; exit 1; }
fi
echo "deps ready in $PWD"
