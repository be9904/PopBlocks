#!/usr/bin/env bash
# TRELLIS.2 (microsoft/TRELLIS.2-4B) for run_trellis2.py, installed into the current Python next to TRELLIS v1 and FLUX.
# Separate from setup_trellis.sh: its own folder (models/TRELLIS.2), and it never changes torch, torchvision,
# transformers, diffusers, numpy or pillow (they are pinned to the installed versions during every pip call).
# TRELLIS.2's own setup.sh is NOT used: with --new-env it installs torch 2.6 + CUDA 12.4 (no RTX 50 support), --basic
# changes transformers / pillow and installs gradio, and --flash-attn wants a flash-attn build for this torch.
#
#   bash models/setup_trellis2.sh                              # into python3 (e.g. inside the Docker container)
#   PYTHON=/opt/conda/bin/python bash models/setup_trellis2.sh  # into another Python
#   SKIP_INSTALL=1 bash models/setup_trellis2.sh                # clone only
#   FLASH_ATTN=1 bash models/setup_trellis2.sh                  # also try to build flash-attn (slow, optional:
#                                                               # run_trellis2.py uses PyTorch SDPA without it)
# Needs: Linux, NVIDIA GPU with 24 GB or more, the CUDA toolkit (nvcc) with the same major version as torch's CUDA and
#        12.8 or newer for RTX 50xx, git (with access to github.com and gitlab.com), about 5 GB for the builds, and
#        about 20 GB of model weights in the Hugging Face cache on the first run (not measured).
# Back up the working container first (on the host): docker commit <container> popblocks:before-trellis2
set -euo pipefail
cd "$(dirname "$0")"
HERE=$(pwd)
PYTHON=${PYTHON:-python3}
REPO_URL=${TRELLIS2_URL:-https://github.com/microsoft/TRELLIS.2}
REPO_COMMIT=75fbf0183001ed9876c8dbb35de6b68552ee08bd        # 2026-06-05
CUMESH_COMMIT=12289e1062f0603f2f0d0771b02e1395d247f26f      # 2026-05-09, includes the Blackwell (sm_120) fix
FLEXGEMM_COMMIT=6dd94a859c26ee8246888502eada3dd8ad85532e    # 2026-04-22
NVDIFFRAST_TAG=v0.4.0                                       # the version TRELLIS.2's setup.sh uses
BUILD="$HERE/_build_trellis2"

# 1) repository, pinned (o-voxel's Eigen comes as a git submodule)
if [ ! -d TRELLIS.2 ]; then
  git clone "$REPO_URL" TRELLIS.2
  git -C TRELLIS.2 checkout -q "$REPO_COMMIT"
  git -C TRELLIS.2 submodule update --init --recursive
  echo "TRELLIS.2 cloned at ${REPO_COMMIT:0:7}"
fi
[ "${SKIP_INSTALL:-0}" = 1 ] && exit 0

# 2) checks: torch with CUDA, a matching nvcc, the GPU architecture to build for
PYTHON=$(command -v "$PYTHON")
TORCH_CUDA=$("$PYTHON" -c 'import torch; print(torch.version.cuda or "")')
[ -n "$TORCH_CUDA" ] || { echo "error: the torch in $PYTHON has no CUDA (run setup_trellis.sh first)"; exit 1; }
NVCC=""
for c in "${CUDA_HOME:+$CUDA_HOME/bin/nvcc}" "$(command -v nvcc || true)" /usr/local/cuda/bin/nvcc; do
  if [ -n "$c" ] && [ -x "$c" ]; then NVCC=$c; break; fi
done
if [ -z "$NVCC" ]; then
  echo "error: no nvcc. The CUDA extensions (CuMesh, FlexGEMM, o-voxel, nvdiffrast) are compiled here."
  echo "       Install the CUDA toolkit $TORCH_CUDA (for example the cuda-toolkit-${TORCH_CUDA/./-} package from NVIDIA's"
  echo "       apt repository, or use a CUDA -devel image), then run this again, or set CUDA_HOME."
  exit 1
fi
CUDA_HOME=$(dirname "$(dirname "$NVCC")")
export CUDA_HOME
NVCC_VER=$("$NVCC" --version | sed -n 's/.*release \([0-9]*\.[0-9]*\).*/\1/p')
ARCH=${TORCH_CUDA_ARCH_LIST:-$("$PYTHON" -c 'import torch; print("%d.%d" % torch.cuda.get_device_capability(0)) if torch.cuda.is_available() else print("12.0")')}
export TORCH_CUDA_ARCH_LIST=$ARCH
export MAX_JOBS=${MAX_JOBS:-8}
echo "python: $PYTHON"
echo "torch CUDA $TORCH_CUDA, nvcc $NVCC_VER ($NVCC), building for compute capability $ARCH, MAX_JOBS=$MAX_JOBS"
if [ "${NVCC_VER%%.*}" != "${TORCH_CUDA%%.*}" ]; then
  echo "error: nvcc $NVCC_VER and torch's CUDA $TORCH_CUDA have different major versions; extensions would not load."
  exit 1
fi
if [ "${ARCH%%.*}" -ge 12 ] && "$PYTHON" -c "import sys; v=tuple(map(int,'$NVCC_VER'.split('.'))); sys.exit(0 if v < (12, 8) else 1)"; then
  echo "error: compute capability $ARCH (RTX 50xx) needs nvcc 12.8 or newer, found $NVCC_VER."
  exit 1
fi

# 3) pip: same rules as setup_trellis.sh, and the main packages pinned to what is installed now
if "$PYTHON" -c 'import os, sysconfig, sys; sys.exit(0 if os.path.exists(os.path.join(sysconfig.get_path("stdlib"), "EXTERNALLY-MANAGED")) else 1)'; then
  export PIP_BREAK_SYSTEM_PACKAGES=1
fi
export PIP_ROOT_USER_ACTION=ignore
mkdir -p "$BUILD"
"$PYTHON" -m pip freeze 2>/dev/null | grep -iE '^(torch|torchvision|transformers|diffusers|numpy|pillow|triton)==' \
  > "$BUILD/constraints.txt" || true
echo "kept as they are:"; sed 's/^/  /' "$BUILD/constraints.txt"
PIP=("$PYTHON" -m pip install -c "$BUILD/constraints.txt")

# small Python packages TRELLIS.2 imports (timm / kornia: RMBG-2.0's model code; plyfile / zstandard: o-voxel)
"${PIP[@]}" timm kornia plyfile zstandard easydict opencv-python-headless trimesh

# 4) CUDA extensions, compiled for this GPU against this torch (no build isolation, no dependency changes)
fetch() {  # url, folder, commit or tag
  rm -rf "${BUILD:?}/${2:?}"
  git clone --recursive "$1" "$BUILD/$2"
  git -C "$BUILD/$2" checkout -q "$3"
  git -C "$BUILD/$2" submodule update --init --recursive
}
if "$PYTHON" -c "import nvdiffrast.torch" 2>/dev/null; then
  echo "nvdiffrast already installed"
else
  fetch https://github.com/NVlabs/nvdiffrast.git nvdiffrast "$NVDIFFRAST_TAG"
  "${PIP[@]}" --no-build-isolation --no-deps "$BUILD/nvdiffrast"
fi
fetch https://github.com/JeffreyXiang/CuMesh.git CuMesh "$CUMESH_COMMIT"
"${PIP[@]}" --no-build-isolation --no-deps "$BUILD/CuMesh"
fetch https://github.com/JeffreyXiang/FlexGEMM.git FlexGEMM "$FLEXGEMM_COMMIT"
"${PIP[@]}" --no-build-isolation --no-deps "$BUILD/FlexGEMM"
rm -rf "$BUILD/o-voxel" && cp -r TRELLIS.2/o-voxel "$BUILD/o-voxel"
"${PIP[@]}" --no-build-isolation --no-deps "$BUILD/o-voxel"

if [ "${FLASH_ATTN:-0}" = 1 ]; then
  echo "building flash-attn (can take an hour or more; if it fails, run_trellis2.py still works with PyTorch SDPA)"
  "${PIP[@]}" --no-build-isolation --no-deps flash-attn || echo "warning: flash-attn did not build; SDPA will be used"
fi

# 5) check that everything imports with the torch that FLUX / TRELLIS v1 use
"$PYTHON" - <<'PY'
import os, sys
sys.path.insert(0, "TRELLIS.2")
os.environ.setdefault("ATTN_BACKEND", "sdpa")
os.environ.setdefault("SPARSE_ATTN_BACKEND", "flash_attn")
import torch, nvdiffrast.torch, cumesh, flex_gemm, o_voxel
from trellis2.pipelines import Trellis2ImageTo3DPipeline
print("TRELLIS.2 imports OK with torch", torch.__version__, "CUDA", torch.version.cuda)
PY
rm -rf "$BUILD"
echo
echo "done. The first run downloads microsoft/TRELLIS.2-4B, DINOv3 and RMBG-2.0 into the Hugging Face cache."
echo "DINOv3 (facebook/dinov3-vitl16-pretrain-lvd1689m) is gated: accept its licence on huggingface.co with your account,"
echo "then export HF_TOKEN=... (or: hf auth login). If RMBG-2.0 cannot be downloaded, run_trellis2.py uses rembg u2net."
echo "test:     CUDA_VISIBLE_DEVICES=0 $PYTHON models/run_trellis2.py --image <picture.png> --out out/test2.glb"
echo "genserver: python3 genserver.py --gpu 0 --host 0.0.0.0 --no-fbx --trellis-script ../blockstage/models/run_trellis2.py"
