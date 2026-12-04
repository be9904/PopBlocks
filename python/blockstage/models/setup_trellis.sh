#!/usr/bin/env bash
# TRELLIS v1 + FLUX.2 klein 실행 환경을 models/ 아래에 만든다.
#   bash models/setup_trellis.sh
# 필요: Linux x86_64, NVIDIA GPU(24 GB 이상 권장), Python 3.10, git, 디스크 약 9 GB(+ 모델 가중치 약 25 GB는 HF 캐시)
set -euo pipefail
cd "$(dirname "$0")"
HERE=$(pwd)
PYTHON=${PYTHON:-python3.10}
TRELLIS_URL=${TRELLIS_URL:-https://github.com/microsoft/TRELLIS}
TRELLIS_COMMIT=193e0502b5cb3eb5997ec457d5340e95d09b158e

# 1) 저장소: 고정 커밋을 받고 로컬 패치 적용 (xformers/flash-attn 없이 도는 SDPA 백엔드, open3d·kaolin 의존 제거)
if [ ! -d TRELLIS ]; then
  git clone "$TRELLIS_URL" TRELLIS
  git -C TRELLIS checkout -q "$TRELLIS_COMMIT"
  git -C TRELLIS submodule update --init --recursive
  git -C TRELLIS apply "$HERE/patches/trellis.patch"
  git -C TRELLIS/trellis/representations/mesh/flexicubes apply "$HERE/patches/flexicubes.patch"
  echo "TRELLIS cloned and patched"
fi
[ "${SKIP_VENV:-0}" = 1 ] && exit 0

# 2) 파이썬 환경 (torch 2.11 + CUDA 12.8 휠. RTX 50 시리즈 포함)
[ -d .venv ] || "$PYTHON" -m venv .venv
PIP=".venv/bin/pip"
$PIP install -U pip
$PIP install torch==2.11.0 torchvision==0.26.0 --index-url https://download.pytorch.org/whl/cu128
$PIP install -r requirements.lock.txt

# 3) 래스터라이저 확장 (nvdiffrast, diff-gaussian-rasterization)
#    같은 환경(Python 3.10 + torch 2.11 cu128)이면 미리 빌드한 것을 그대로 쓰고, 안 맞으면 소스에서 빌드한다.
rm -rf TRELLIS/extlib && cp -r extlib_prebuilt TRELLIS/extlib
if .venv/bin/python -c "import sys; sys.path.insert(0, 'TRELLIS/extlib'); import nvdiffrast.torch, diff_gaussian_rasterization" 2>/dev/null; then
  echo "prebuilt extensions OK"
else
  echo "prebuilt extensions do not load here -> building from source (needs the CUDA toolkit / nvcc)"
  rm -rf TRELLIS/extlib
  $PIP install setuptools wheel
  $PIP install --no-build-isolation git+https://github.com/NVlabs/nvdiffrast.git
  rm -rf _build && git clone --recursive https://github.com/autonomousvision/mip-splatting.git _build/mip-splatting
  $PIP install --no-build-isolation _build/mip-splatting/submodules/diff-gaussian-rasterization/
  rm -rf _build
fi
echo "done. test:  CUDA_VISIBLE_DEVICES=0 models/.venv/bin/python models/run_trellis.py --text \"a wooden counter\" --out out/test.glb"
