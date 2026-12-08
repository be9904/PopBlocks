# Blockstage — 블록 배치 → 3D 공간 프로토타입

판 위의 블록(ID 있음)을 가구/오브젝트의 자리표시자로 보고, 텍스트 프롬프트로
블록별 3D 형상을 생성해 보는 실험용 코드입니다. 생성 방식은 세 가지가 들어 있습니다.

| 방식 | 필요한 것 | 결과 |
|---|---|---|
| **A. Claude shape program** (`gen.py`) | 인터넷 + 로그인된 `claude` CLI. GPU 불필요 | 프리미티브 조합 JSON (로우폴리, 치수 정확) |
| **B. TRELLIS text→3D** (`models/run_trellis.py --text`) | NVIDIA GPU 약 12 GB | 텍스처 GLB |
| **C. FLUX.2 klein → TRELLIS image→3D** (`bench/run_klein.py` + `run_trellis.py --image`) | NVIDIA GPU 약 19 GB | 텍스처 GLB (품질이 가장 좋음) |

A만 써 볼 거라면 "빠른 시작"까지만 보면 됩니다. 결과물(컨셉 JSON, 렌더, 비교 시트, 데모 영상)도
같이 들어 있어서 아무것도 설치하지 않고 `viewer/blockstage.html`과 `bench/report.html`을
브라우저로 열어 볼 수 있습니다.

## 빠른 시작 (A. Claude)

```bash
python3.10 -m venv .venv && .venv/bin/pip install -r requirements.txt   # bpy 4.0은 Python 3.10 전용
# Claude Code CLI 설치 후 `claude` 로 한 번 로그인해 둘 것 (API 키는 쓰지 않음)

# 장면 전체: 배치(scene.json) + 컨셉 문장 → 모든 블록의 형상
python3 gen.py scene "네온 사이버펑크 스니커즈 드롭 팝업" --name neon_drop
# 블록 하나만 다시: 블록 id + 프롬프트
python3 gen.py block B02 "유리 진열 케이스, 안에 운동화 3켤레" --concept neon_drop

python3 build_viewer.py                      # viewer/blockstage.html 갱신 → 브라우저로 열기
.venv/bin/python render.py concept neon_drop # Blender 렌더 → renders/
.venv/bin/python render.py inputs            # scene.json을 바꿨으면 입력 이미지 재생성 → inputs/
```

`gen.py`의 입력은 텍스트뿐입니다(블록 id·종류·위치·yaw + 컨셉 문장). 이미지나 3D는 넣지 않습니다.
`gen.py`, `build_viewer.py`는 표준 라이브러리만 쓰므로 venv 없이도 돕니다.

뷰어에서 블록을 옮긴 뒤 "현재 배치 JSON 복사"로 받은 내용을 `scene.json`에 넣으면
같은 배치로 입력 이미지를 다시 뽑을 수 있습니다. 형상은 블록 로컬 좌표로 저장되므로
블록을 옮기거나 돌려도 다시 생성할 필요가 없습니다.

## 구성

| 경로 | 내용 |
|---|---|
| `scene.json` | 입력 배치. 8×6 m 팝업 스토어, 블록 12개. 블록은 기본(0.8 m 정육면체, 실물 40 mm)과 2칸(1.6×0.8×0.8 m) 두 종류이고, 블록마다 id·종류·위치·yaw만 있음 |
| `SHAPE_SPEC.md` | LLM이 블록 하나를 3D로 쓰는 형식 (box/cyl/sph/tor 프리미티브 JSON) |
| `gen.py`, `shapes.py` | Claude 호출과 결과 검증. 블록 바닥 면적 밖으로 나가는 파트는 검증 후 재요청 |
| `concepts/*.json` | 컨셉별 생성 결과: 블록 id → 라벨, 프롬프트, shape program |
| `render.py` | 입력 이미지와 컨셉 결과를 Blender(`bpy`)로 렌더 → `inputs/`, `renders/` |
| `viewer/` | 블록을 끌어 옮기는 three.js 뷰어 (`build_viewer.py`가 `template.html`에 데이터를 넣어 `blockstage.html` 생성) |
| `record_demo.py` | 뷰어를 헤드리스 Chromium으로 돌려 데모 영상 녹화 → `demo/blockstage_demo.mp4` (playwright, ffmpeg, Noto CJK 글꼴 필요) |
| `models/` | TRELLIS 실행 스크립트 `run_trellis.py`, 환경 설치 `setup_trellis.sh`, TRELLIS 패치 |
| `bench/` | 세 방식 비교 실험: 프롬프트, 실행 스크립트, 결과(`out/`), 정리 페이지 `report.html` |

`inputs/` 이미지(1280×960, persp / top 두 시점): `*_graybox.png`(무채색 블록 장면, 이미지 모델 입력),
`*_ids.png`(블록별 색 + ID), `*_depth.png`(16-bit depth), `*_seg.png`(블록별 마스크, 색↔ID는 `meta.json`).

## TRELLIS / FLUX.2 klein (B, C)

```bash
bash models/setup_trellis.sh      # TRELLIS 고정 커밋 clone + 패치, 패키지를 지금 파이썬(python3)에 바로 설치 (약 9 GB)
                                  # 다른 파이썬: PYTHON=/opt/conda/bin/python bash models/setup_trellis.sh
export CUDA_VISIBLE_DEVICES=0     # run_trellis.py는 이 변수가 없으면 실행을 거부함 (공용 서버 보호용)

# B. 텍스트 → 3D
python3 models/run_trellis.py --text "a wooden retail counter" --out out/counter.glb
# C. 텍스트 → 이미지(FLUX.2 klein) → 3D
python3 models/run_trellis.py --image some_object.png --out out/object.glb
```

- 모델 가중치는 첫 실행 때 Hugging Face에서 받습니다(`microsoft/TRELLIS-text-xlarge`, `microsoft/TRELLIS-image-large`,
  `black-forest-labs/FLUX.2-klein-4B`, 합쳐서 약 25 GB).
- 원본 TRELLIS는 xformers/flash-attn, kaolin, open3d가 필요해서 RTX 50 시리즈 + 최신 torch에서 설치가 어렵습니다.
  `models/patches/`가 이를 우회합니다(sparse attention에 PyTorch SDPA 백엔드 추가, open3d·kaolin을 선택 의존으로 변경).
- `models/extlib_prebuilt/`는 nvdiffrast와 diff-gaussian-rasterization을 **Python 3.10 + torch 2.11 + CUDA 12.8**용으로
  빌드한 것입니다. 환경이 다르면 설치 스크립트가 소스 빌드로 넘어갑니다(CUDA toolkit 필요).
  두 라이브러리는 비상업 연구용 라이선스이므로 각 폴더의 LICENSE를 확인하세요.
- **검증 범위**: 설치 스크립트의 clone + 패치 단계는 새로 받아서 원래 작업 트리와 동일함을 확인했고,
  미리 빌드한 확장도 위 환경에서 로드됩니다. venv를 처음부터 새로 만드는 단계와 소스 빌드 경로는
  다른 컴퓨터에서 돌려 보지 않았습니다. `requirements.lock.txt`는 실제로 동작한 환경의 버전 목록입니다.

## 비교 실험 다시 돌리기 (`bench/`)

RTX 5090 한 장, 프롬프트 8개(오브젝트 4종 × 스타일 2종, `bench/prompts.json`) × seed 0.
결과 시트는 `bench/out/comparison.png`, 정리 페이지는 `bench/report.html`.

| 방식 | 오브젝트당 시간 | GPU 메모리 | 요약 |
|---|---|---|---|
| Claude shape program | 10–28 s | 없음 | 형태·치수·스타일 정확, 표면은 로우폴리 |
| TRELLIS text-xlarge | 14–24 s | 12 GB | 디테일은 많지만 프롬프트에서 자주 벗어남 |
| FLUX.2 klein → TRELLIS image-large | 1 s + 14–38 s | 19 / 14 GB | 텍스처 메시 품질이 가장 좋음. 네온 발광은 사라짐 |
| 장면 렌더 → FLUX.2 klein (2D) | 2.2 s/장 | 19 GB | 그레이박스 입력은 상자로 남고, Claude 3D 렌더 입력은 실사처럼 바뀜 |

```bash
cd bench && export CUDA_VISIBLE_DEVICES=0 PY=../models/.venv/bin/python
python3 run_claude.py                 # Claude 기준선. 결과 ../concepts/bench_*.json 을 concepts_bench/ 로 옮길 것
$PY run_klein.py                      # 텍스트 → 오브젝트 이미지(out/klein_img/), 그레이박스 → 장면 이미지
$PY run_klein_refine.py               # Claude 장면 렌더 → 실사 이미지
$PY ../models/run_trellis.py --jobs jobs_trellis_text.json > out/trellis_text.jsonl
$PY ../models/run_trellis.py --jobs jobs_trellis_img.json  > out/trellis_img.jsonl
../.venv/bin/python render_sheet.py   # 같은 카메라로 렌더해 out/comparison.png 생성
python3 build_report.py               # web/*.jpg 를 넣어 report.html 생성
```

jobs 파일의 경로는 `bench/` 기준 상대 경로라서 반드시 `bench/` 안에서 실행해야 합니다.
Shap-E도 시험했지만 형상이 뭉개져 쓸 수 없어서 코드와 결과에서 뺐습니다.

## 알아둘 점

- 확산 모델 결과는 seed 하나로 한 번씩만 돌린 것이고, 품질 평가는 렌더를 눈으로 보고 한 것입니다.
- TRELLIS 결과를 블록에 맞춰 장면에 넣는 연결(바닥 면적 맞춤, 앞면 방향 정렬)은 아직 없습니다.
  뷰어와 `render.py`는 Claude shape program만 다룹니다.
- TRELLIS 코드는 MIT, FLUX.2 klein 4B는 Apache-2.0입니다. 쓰기 전에 각 저장소에서 다시 확인하세요.
