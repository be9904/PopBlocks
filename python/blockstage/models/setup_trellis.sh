#!/usr/bin/env bash
# TRELLIS v1 + FLUX.2 klein 실행 환경을 지금 쓰는 파이썬에 바로 설치한다 (가상환경을 만들지 않음).
#   bash models/setup_trellis.sh                                # python3에 설치 (Docker 컨테이너 안에서 쓰는 용도)
#   PYTHON=/opt/conda/bin/python bash models/setup_trellis.sh   # 다른 파이썬에 설치
#   SKIP_INSTALL=1 bash models/setup_trellis.sh                 # TRELLIS clone + 패치만
# 주의: 이 파이썬의 torch / torchvision을 torch 2.11 + CUDA 12.8 휠로 바꾸고, 나머지 패키지도
#       requirements.lock.txt 버전으로 맞춘다. 다른 프로젝트와 같이 쓰는 파이썬이면 그쪽 버전이 바뀔 수 있다.
# 필요: Linux x86_64, NVIDIA GPU(24 GB 이상 권장, 드라이버가 CUDA 12.8 이상 지원), Python 3.10 권장, git,
#       디스크 약 9 GB(+ 모델 가중치 약 25 GB는 HF 캐시)
set -euo pipefail
cd "$(dirname "$0")"
HERE=$(pwd)
PYTHON=${PYTHON:-python3}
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
[ "${SKIP_INSTALL:-${SKIP_VENV:-0}}" = 1 ] && exit 0

# 2) 패키지를 $PYTHON에 바로 설치 (torch 2.11 + CUDA 12.8 휠. RTX 50 시리즈 포함)
if [ -e .venv ]; then
  echo "note: models/.venv exists and genserver.py prefers it over this Python."
  echo "      If it is a leftover (for example from a failed venv setup), delete it: rm -rf models/.venv"
fi
PYTHON=$(command -v "$PYTHON")
PYVER=$("$PYTHON" -c 'import sys; print("%d.%d" % sys.version_info[:2])')
echo "installing into: $PYTHON (Python $PYVER)"
if [ "$PYVER" != "3.10" ]; then
  echo "warning: Python $PYVER. requirements.lock.txt and the prebuilt extensions were made with Python 3.10:"
  echo "         some pinned packages may have no wheel for $PYVER, and the extensions will be built from source (needs nvcc)."
fi
# Debian/Ubuntu 시스템 파이썬(PEP 668)은 이 표시가 있으면 pip 설치를 거부한다 → 이 스크립트에서만 허용
if "$PYTHON" -c 'import os, sysconfig, sys; sys.exit(0 if os.path.exists(os.path.join(sysconfig.get_path("stdlib"), "EXTERNALLY-MANAGED")) else 1)'; then
  echo "note: this Python is marked 'externally managed'; installing with --break-system-packages"
  export PIP_BREAK_SYSTEM_PACKAGES=1
fi
export PIP_ROOT_USER_ACTION=ignore   # Docker 안에서 root로 설치할 때 경고 끄기
if ! "$PYTHON" -m pip --version >/dev/null 2>&1; then
  echo "pip is missing for $PYTHON -> installing pip"
  "$PYTHON" -m ensurepip --upgrade 2>/dev/null || curl -sS https://bootstrap.pypa.io/get-pip.py | "$PYTHON"
fi
PIP=("$PYTHON" -m pip)
"${PIP[@]}" install -U pip
"${PIP[@]}" install torch==2.11.0 torchvision==0.26.0 --index-url https://download.pytorch.org/whl/cu128
"${PIP[@]}" install -r requirements.lock.txt

# 3) 래스터라이저 확장 (nvdiffrast, diff-gaussian-rasterization)
#    같은 환경(Python 3.10 + torch 2.11 cu128)이면 미리 빌드한 것을 그대로 쓰고, 안 맞으면 소스에서 빌드한다.
rm -rf TRELLIS/extlib && cp -r extlib_prebuilt TRELLIS/extlib
if "$PYTHON" -c "import sys; sys.path.insert(0, 'TRELLIS/extlib'); import nvdiffrast.torch, diff_gaussian_rasterization" 2>/dev/null; then
  echo "prebuilt extensions OK"
else
  echo "prebuilt extensions do not load here -> building from source (needs the CUDA toolkit / nvcc)"
  rm -rf TRELLIS/extlib
  "${PIP[@]}" install setuptools wheel
  "${PIP[@]}" install --no-build-isolation git+https://github.com/NVlabs/nvdiffrast.git
  rm -rf _build && git clone --recursive https://github.com/autonomousvision/mip-splatting.git _build/mip-splatting
  "${PIP[@]}" install --no-build-isolation _build/mip-splatting/submodules/diff-gaussian-rasterization/
  rm -rf _build
fi
echo "done. test:  CUDA_VISIBLE_DEVICES=0 $PYTHON models/run_trellis.py --text \"a wooden counter\" --out out/test.glb"
echo "genserver.py uses this Python by itself when it runs on it (no models/.venv), or pass --trellis-python $PYTHON"
