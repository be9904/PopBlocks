# PopBlocks: 블럭 보드 + Unity

ESP32 블럭 보드가 Wi-Fi로 PC에 블럭 위치를 보내고, Unity가 받아서 그 칸에 물건을 놓는 데 필요한 파일이에요.
메시지 형식은 **docs/PROTOCOL.ko.md**(한국어), **docs/PROTOCOL.md**(영어, 외국인 팀원용)에 있어요. 영어 안내는 README.md예요.

## 저장소 구조

```
PopBlocks/                           저장소 맨 위가 Unity 프로젝트
├─ Assets/Scripts/BlockBoard/        Unity 스크립트 (receiver, spawner, area, replay)
├─ Assets/Scripts/Generation/        AI 생성 클라이언트: 프롬프트 → 칸 위의 오브젝트
├─ Assets/BlockBoardScenarios/       보드 없이 시험하는 시나리오 파일
├─ python/tools/                     fake_board.py, udp_monitor.py, replay_board.py, bridge.py
├─ python/genserver/                 AI 생성 서버 (Claude API, FLUX + TRELLIS), to_unity.py
├─ python/blockstage/                서버가 가져다 쓰는 AI 모델 벤치마크 코드
├─ esp32/                            펌웨어 (Wi-Fi 버전, v3)
├─ docs/                             PROTOCOL (영어, 한국어), SCENARIOS, PIPELINE
└─ README.md, README.ko.md
```
 Unity 스크립트와 PC 도구의 주석과 출력은 팀원을 위해 영어로 되어 있어요.

## 파일

| 파일 | 어디서 | 하는 일 |
|---|---|---|
| `esp32/block_scanner_v3/block_scanner_v3.ino` | ESP32 | Wi-Fi 없는 이전 버전 (실제 보드에서 시험 완료) |
| `esp32/block_scanner_wifi/block_scanner_wifi.ino` | ESP32 | 블럭 인식 + Wi-Fi(UDP)로 JSON 전송. 시리얼 모니터 출력은 지금처럼 보기 편한 모드 |
| `Assets/Scripts/BlockBoard/BlockBoardReceiver.cs` | Unity | UDP 받기, 구독, 빠진 패킷 복구, 칸 상태 관리. 이벤트 `BlockPlaced`, `BlockRemoved`, `UnknownBlock` |
| `Assets/Scripts/BlockBoard/BlockBoardSpawner.cs` | Unity | 예제: 이벤트를 받아 칸 위치에 프리팹을 만들고 지움 |
| `Assets/Scripts/BlockBoard/BlockBoardArea.cs` | Unity | 뼈대: 바닥에 실제 크기 보드 영역(테두리, 칸, 라벨, 서 있는 공간)을 그리고 시작할 때 사용자 앞에 놓음. 스포너와 연결 |
| `Assets/Scripts/BlockBoard/BlockBoardReplay.cs` | Unity | 시나리오 파일을 리시버에 재생 (보드, 네트워크 없이). 리시버의 `Use Network`를 끄고 사용 |
| `Assets/BlockBoardScenarios/*.txt` | Unity / PC | 프롬프트가 포함된 블럭 입력 시나리오 3개 (docs/SCENARIOS.md) |
| `python/tools/replay_board.py` | PC | 시나리오 파일을 실제 보드처럼 UDP로 재생 |
| `python/tools/udp_monitor.py` | PC | Unity 없이 Wi-Fi 메시지가 오는지 확인 |
| `python/tools/fake_board.py` | PC | 보드 없이 Unity 개발용 가짜 보드 |
| `python/tools/bridge.py` | PC | Wi-Fi가 안 될 때 USB 선으로 받아 Unity에 넘김 (예비용) |
| `Assets/Scripts/Generation/*.cs` | Unity | 프롬프트와 보드 상태를 AI 서버에 보내고, 블럭 종류마다 오브젝트를 만들어 스포너에 넘김 |
| `python/genserver/genserver.py` | PC / GPU 서버 | AI 생성 서버. 모드 `claude`(메인), `flux_trellis`, `mock`, `mock_glb` |
| `python/genserver/to_unity.py` | PC | 생성된 오브젝트를 Unity에 넣을 `.obj`/`.mtl`, `.glb` 파일로 변환 |
| `docs/PIPELINE.md` | 문서 | AI 파이프라인 설정, HTTP 형식, 좌표, 문제 해결 (영어) |
| `docs/PROTOCOL.md`, `docs/PROTOCOL.ko.md` | 문서 | 메시지 형식, 좌표, 받는 규칙 (영어, 한국어) |
| `README.md`, `README.ko.md` | 문서 | 이 안내 (영어, 한국어) |

## 1. 네트워크 고르기

ESP32와 PC가 **같은 Wi-Fi**에 있어야 해요. ESP32는 **2.4GHz만** 돼요.

| 방법 | 설정 | 장점 | 주의 |
|---|---|---|---|
| 가. 휴대폰 핫스팟 | `WIFI_AP_MODE 0`, SSID와 비밀번호 입력 | 어디서나 됨, PC 인터넷도 됨 | iPhone은 "호환성 최대화"를 켜야 2.4GHz |
| 나. 연구실 공유기 | `WIFI_AP_MODE 0` | 안정적 | 공유기가 기기끼리 통신을 막으면 안 됨 |
| 다. ESP32가 Wi-Fi를 만듦 | `WIFI_AP_MODE 1` | 공유기 필요 없음 | PC가 그 Wi-Fi에 붙는 동안 인터넷이 끊김 (유선 랜이 있으면 괜찮음) |

학교 Wi-Fi(로그인이 필요한 엔터프라이즈 방식, eduroam 등)는 ESP32 연결이 어렵고, 기기끼리 통신을 막아 둔 경우가 많아서 추천하지 않아요. KAIST 망에서 실제로 되는지는 확인하지 못했어요.

## 2. ESP32

1. `block_scanner_wifi.ino`를 Arduino IDE에서 열어요.
2. 맨 위 설정을 바꿔요.
   ```cpp
   #define USE_MUX 0          // MUX를 연결했으면 1
   #define WIFI_AP_MODE 0     // 1장에서 고른 방법
   const char* WIFI_SSID = "YOUR_WIFI_NAME";      // 핫스팟/공유기 이름
   const char* WIFI_PASS = "YOUR_WIFI_PASSWORD";  // 비밀번호
   ```
3. 업로드하고 시리얼 모니터(115200)를 열면 이렇게 나와요.
   ```
   [     2.3초] Wi-Fi 연결됨: ESP32 주소 192.168.0.23 (Unity에 이 주소를 적어도 돼요)
   [     5.1초] Unity 연결됨: 192.168.0.12:5005 (1대)
   ```
4. 블럭 인식과 시리얼 출력은 지금 쓰는 v3와 같아요. 전압 표(`BLOCKS`)에 R3k3(2101 mV)도 들어 있어요.

## 3. PC에서 먼저 확인 (Unity 없이)

```
python python/tools/udp_monitor.py
python python/tools/udp_monitor.py --esp 192.168.0.23   # 안 되면 ESP32 주소를 직접
```
블럭을 놓았을 때 `placed  R1C1  R10k`가 나오면 성공이에요. 확인이 끝나면 이 프로그램은 꺼요 (Unity와 같은 포트를 써요).

## 4. Unity

1. `Assets/Scripts/BlockBoard/`의 두 스크립트를 Unity 프로젝트의 `Assets/` 아래에 넣어요 (이 저장소가 Unity 프로젝트라 이미 들어 있어요).
2. 빈 GameObject를 만들고 두 스크립트를 붙여요.
3. Play. Console에 `[BlockBoard] Board connected`가 나오고, 블럭을 놓으면 그 칸에 색 큐브가 생겨요.
4. 연결이 안 되면 Receiver의 `Esp Address`에 시리얼 모니터에 나온 ESP32 주소를 적어요.
5. Spawner의 `Prefabs`에 id(예: `R10k`)와 프리팹을 넣으면 큐브 대신 그 프리팹이 나와요.

## 5. 선 없이 쓰기

데이터는 Wi-Fi로 가지만 전원은 필요해요. ESP32 USB 포트에 **보조배터리**를 꽂으면 PC와 선 없이 쓸 수 있어요. 보조배터리 중에는 전류가 적으면 몇십 초 뒤 저절로 꺼지는 제품이 있어요. 그러면 다른 보조배터리를 써 보세요.

## 6. 안 될 때

| 증상 | 확인할 것 |
|---|---|
| 시리얼에 "Wi-Fi 다시 접속 시도"만 반복 | SSID, 비밀번호 오타. 2.4GHz인지 (iPhone 핫스팟은 "호환성 최대화") |
| Wi-Fi는 연결됐는데 PC/Unity에 아무것도 안 옴 | PC가 같은 Wi-Fi인지. Windows 방화벽에서 Python과 Unity Editor를 허용(처음 실행할 때 뜨는 창에서 "허용"). Wi-Fi 네트워크 종류를 "개인"으로 |
| `WIFI_AP_MODE 1`인데 안 옴 | ESP32 Wi-Fi는 Windows가 "공용 네트워크"로 잡는 경우가 많아요. 방화벽에서 공용도 허용하거나 네트워크를 "개인"으로 바꿔요 |
| Unity Console에 "5005번 포트를 열 수 없어요" | udp_monitor.py나 다른 Unity 창이 켜져 있는지 |
| 브로드캐스트로 못 찾음 | Receiver `Esp Address`(또는 `udp_monitor.py --esp`)에 ESP32 주소를 직접 |
| Wi-Fi를 켠 뒤 블럭이 `? 모름`으로 나옴 | Wi-Fi가 전압을 조금 흔들 수 있어요. `? 모름` 줄의 mV를 `BLOCKS` 표에 반영 |
| Wi-Fi가 끝내 안 됨 | 예비: `SERIAL_HUMAN 0`으로 올리고 USB 선 + `python python/tools/bridge.py --port COM5`. Unity 쪽은 그대로 |

## 7. 확인한 것과 아직 모르는 것

- PC 시뮬레이션: 펌웨어(Wi-Fi 부분을 실제 UDP로 흉내 냄) → udp_monitor.py, 펌웨어 → Unity Receiver, fake_board.py → Unity Receiver 모두 이벤트가 맞게 오는 것을 확인했어요.
- Unity Receiver: 빠진 이벤트를 state로 복구, 같은 메시지 두 번, 늦게 온 옛 메시지, ESP32 재시작을 시험했어요.
- **아직 안 해 본 것:** 실제 ESP32로 Wi-Fi 펌웨어 컴파일과 실행, 실제 Unity 에디터에서 실행. Unity 스크립트는 가짜 UnityEngine으로 컴파일(C# 7.2)만 확인했어요.
- AI 파이프라인: mock 모드, 가짜 Claude API, 가짜 FLUX/TRELLIS 스크립트로 시험했어요. 실제 Claude API, 실제 GPU, Unity 에디터에서는 아직 안 해 봤어요 (docs/PIPELINE.md).
