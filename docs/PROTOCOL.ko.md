# 블럭 보드 메시지 형식 (프로토콜 v1)

Unity 쪽 구현을 위한 문서예요. ESP32 보드가 Wi-Fi로 무엇을, 어떤 형식으로 보내는지 정리했어요. 영어판은 PROTOCOL.md예요.

> 바로 쓰려면 `Assets/Scripts/BlockBoard/BlockBoardReceiver.cs`를 쓰세요. 아래 네트워크 처리(구독, 중복 제거, 빠진 패킷 복구)를 전부 해 주고, 이벤트 3개만 받으면 돼요. 직접 구현할 때만 4장과 6장을 자세히 보면 돼요.

## 1. 한눈에

```
ESP32 (보드)  ──UDP 5005, JSON──▶  PC (Unity)
              ◀──UDP 5006, 구독────
```

| 항목 | 값 |
|---|---|
| 전송 | UDP (같은 Wi-Fi 안) |
| ESP32 → PC | 포트 **5005**. 패킷 하나 = JSON 메시지 하나 (UTF-8, 줄바꿈 없음, 최대 약 400바이트) |
| PC → ESP32 | 포트 **5006**. `{"type":"subscribe","port":5005}`를 **2초마다** |
| 구독이 없을 때 | ESP32가 같은 네트워크 전체(브로드캐스트)로 보냄 |
| 구독 유지 시간 | 10초 동안 subscribe가 안 오면 ESP32가 그 PC로 그만 보냄 |
| 상태 전체 | `state` 메시지를 1초마다, 그리고 칸이 바뀔 때마다 바로 |
| 지연 | 블럭을 놓고 약 0.15초 (스캔 40ms × 3번 확인 + Wi-Fi) |

## 2. 좌표

```
              (사용자 반대쪽, +Z)
        ┌────┬────┬────┬────┐
   R6   │    │    │    │    │   row 5
        ├────┼────┼────┼────┤
   R5   │    │    │    │    │   row 4
        ├────┼────┼────┼────┤
   R4   │    │    │    │    │   row 3
        ├────┼────┼────┼────┤
   R3   │    │    │    │    │   row 2
        ├────┼────┼────┼────┤
   R2   │    │    │    │    │   row 1
        ├────┼────┼────┼────┤
   R1   │    │    │    │    │   row 0   ← 사용자 쪽 (앞)
        └────┴────┴────┴────┘
        ●  C1   C2   C3   C4   → +X
        원점    col 0 ~ col 3
```

- `row`: 0~5 = 보드에 쓰인 R1~R6. **row 0(R1)이 사용자 쪽(앞)**.
- `col`: 0~3 = 보드에 쓰인 C1~C4. **col 0(C1)이 왼쪽**.
- `cell`: 보드 표기 문자열 `"R{row+1}C{col+1}"` (예: row 0, col 2 → `"R1C3"`).
- Unity 위치 (BlockBoardSpawner 기준): 원점 = R1C1의 앞-왼쪽 바깥 모서리, 칸 중심 = `((col + 0.5) × cellSize, 0, (row + 0.5) × cellSize)`.
- 실제 칸 크기(mm)는 출력한 보드에서 재서 `cellSize`에 넣으세요. 이 문서에서는 정하지 않았어요.

## 3. 메시지

모든 메시지에 공통으로 `type`, `seq`(보낸 순서 번호, 0부터 1씩 증가), `ms`(ESP32가 켜진 뒤 ms)가 있어요. 필드는 모두 한 단계(평평한 JSON)라서 Unity `JsonUtility`로 바로 읽혀요.

| type | 언제 | 필드 |
|---|---|---|
| `hello` | ESP32가 Wi-Fi에 붙었을 때, 새 PC가 구독했을 때 | `proto`, `board`, `rows`, `cols` |
| `place` | 칸에 블럭이 놓였을 때 | `row`, `col`, `cell`, `id`, `mv` |
| `remove` | 칸에서 블럭을 뗐을 때 | `row`, `col`, `cell`, `id`(뗀 블럭) |
| `unknown` | 표에 없는 전압의 블럭이 놓였을 때 | `row`, `col`, `cell`, `mv` |
| `state` | 1초마다 + 칸이 바뀔 때마다 | `board`, `rows`, `cols`, `cells`(24개) |
| `prompt` | **보드가 보내지 않음**: UI나 AI 쪽, 또는 시나리오 파일 | `text`, `source` |

### 예시

```json
{"type":"hello","proto":1,"board":"board1","rows":6,"cols":4,"seq":0,"ms":2310}
{"type":"place","row":0,"col":2,"cell":"R1C3","id":"R10k","mv":1389,"seq":7,"ms":5120}
{"type":"remove","row":0,"col":2,"cell":"R1C3","id":"R10k","seq":9,"ms":7300}
{"type":"unknown","row":1,"col":1,"cell":"R2C2","mv":1700,"seq":11,"ms":8000}
{"type":"state","board":"board1","rows":6,"cols":4,"cells":["","","R10k","","","?","","","","","","","","","","","","","","","","","",""],"seq":12,"ms":9000}
```

### 필드 설명

| 필드 | 형식 | 뜻 |
|---|---|---|
| `type` | 문자열 | 위 표의 5가지 |
| `proto` | 정수 | 프로토콜 버전. 지금 1 |
| `board` | 문자열 | 보드 이름 (펌웨어 `BOARD_ID`, 기본 `board1`). 보드가 여러 개일 때 구분용 |
| `rows`, `cols` | 정수 | 6, 4 |
| `row`, `col` | 정수 | 0부터. 2장 참고 |
| `cell` | 문자열 | `"R1C3"` 같은 보드 표기 |
| `id` | 문자열 | 블럭 종류. 5장 참고 |
| `mv` | 정수 | 측정 전압(mV). 디버그용이라 배치에는 안 써도 돼요 |
| `cells` | 문자열 24개 | 순서: R1의 C1~C4, R2의 C1~C4, ..., R6의 C1~C4. 즉 `index = row × 4 + col`. `""` = 빈 칸, `"?"` = 모르는 블럭 |
| `seq` | 정수 | 보낸 순서. ESP32가 다시 켜지면 0부터 다시 시작 |
| `ms` | 정수 | ESP32가 켜진 뒤 시간(ms) |

- 놓인 블럭이 다른 블럭으로 바뀌면 `place`만 와요(`remove` 없이). 받는 쪽은 "그 칸의 이전 블럭을 지우고 새 블럭을 놓기"로 처리하면 돼요. BlockBoardReceiver는 `BlockRemoved` 다음 `BlockPlaced`를 내 줘요.
- 모르는 블럭을 떼면 `remove`의 `id`가 `"?"`예요.

## 4. PC → ESP32 (구독)

| 보내는 내용 | 뜻 |
|---|---|
| `{"type":"subscribe","port":5005}` | 이 PC의 5005번으로 보내 줘. 2초마다 보내야 유지됨. 처음이면 ESP32가 `hello`와 `state`를 바로 보냄 |
| `{"type":"unsubscribe","port":5005}` | 그만 보내도 돼 (프로그램 끝날 때) |
| `{"type":"sync"}` | 지금 `state`를 보내 줘 |

- ESP32 주소를 모르면 그 네트워크의 브로드캐스트 주소(예: `192.168.0.255`)나 `255.255.255.255`의 5006번으로 보내면 돼요.
- ESP32는 PC 최대 4대에 동시에 보낼 수 있어요.

## 5. 블럭 id

지금 펌웨어 표에 있는 이름이에요. 새 블럭을 만들면 이 목록이 늘어나요. Unity에서는 **id → 프리팹** 표로 연결하는 걸 추천해요.

| id | 블럭 안 저항 | 비고 |
|---|---|---|
| `R1k` | 1kΩ | |
| `R2k2` | 2.2kΩ | |
| `R3k3` | 3.3kΩ (추정) | 실측 블럭 있음 |
| `R4k7` | 4.7kΩ | |
| `R10k` | 10kΩ | 실측 블럭 있음 |
| `R22k` | 22kΩ | |
| `R47k` | 47kΩ | |
| `R100k` | 100kΩ | |
| `?` | 표에 없음 | `state`의 `cells`, `unknown` 메시지 |

어떤 id가 게임 속 어떤 물건인지는 팀에서 정하면 돼요.

## 6. UDP라서 생기는 일과 받는 쪽 규칙 (직접 구현할 때)

UDP는 패킷이 가끔 빠지거나, 순서가 바뀌거나, 두 번 올 수 있어요. 그래서 아래처럼 받으면 안전해요. BlockBoardReceiver.cs가 이미 이렇게 해요.

1. **`state`가 정답이에요.** `state`가 오면 내 칸 상태와 비교해서 다른 칸만 바꿔요. `place`나 `remove`가 빠져도 1초 안에 맞춰져요.
2. **`seq`로 중복과 옛 메시지를 버려요.** 마지막으로 받은 `seq` 이하면 버려요.
3. **ESP32 재시작:** `hello`를 받으면 `seq` 기록을 초기화해요. `hello`가 빠졌을 수도 있으니, `ms`가 크게 줄었거나 옛 번호가 3번 연속 오면 재시작으로 보고 받아들여요.
4. **연결 끊김:** 3초 동안 아무 메시지도 없으면 끊긴 걸로 봐요 (`state`가 1초마다 오니까).
5. **구독 유지:** subscribe를 2초마다 보내요.

## 7. Unity에서 쓰기

```csharp
public class MyPlacer : MonoBehaviour
{
    public BlockBoardReceiver receiver;

    void OnEnable()
    {
        receiver.BlockPlaced  += OnPlaced;
        receiver.BlockRemoved += OnRemoved;
        receiver.UnknownBlock += OnUnknown;
    }

    void OnDisable()
    {
        receiver.BlockPlaced  -= OnPlaced;
        receiver.BlockRemoved -= OnRemoved;
        receiver.UnknownBlock -= OnUnknown;
    }

    void OnPlaced(BlockEvent e)  { Debug.Log($"{e.cell} (row {e.row}, col {e.col})에 {e.id}"); }
    void OnRemoved(BlockEvent e) { Debug.Log($"{e.cell}에서 {e.id} 뗌"); }
    void OnUnknown(BlockEvent e) { Debug.Log($"{e.cell}에 모르는 블럭 ({e.mv} mV)"); }
}
```

- 이벤트는 Unity 메인 스레드에서 불려요. 그 안에서 `Instantiate`, `Destroy`를 바로 써도 돼요.
- 지금 상태가 필요하면 `receiver.GetBlock(row, col)`, `receiver.GetAllBlocks()`.
- 연결 상태는 `receiver.IsConnected`, `receiver.ConnectionChanged` 이벤트.
- `BlockBoardSpawner.cs`는 위 이벤트로 칸 위치에 프리팹을 만들고 지우는 예제예요. 그대로 써도 되고, 고쳐서 써도 돼요.
- Play를 시작하면 ESP32가 지금 놓인 블럭을 `state`로 보내 주기 때문에, 이미 놓여 있던 블럭도 `BlockPlaced`로 들어와요 (`mv`는 -1).

## 8. 보드 없이 개발하기

보드, Wi-Fi, Python 없이 블럭 입력(블럭 10개 배치, 프롬프트, 재배치)을 재생하는 시나리오 파일이 있어요. **docs/SCENARIOS.md**(영어)를 보세요. Unity에서는 `BlockBoardReplay.cs`, PC에서는 `python/tools/replay_board.py`로 재생해요.


```
python python/tools/fake_board.py --demo     # 1.5초마다 무작위로 놓고 떼기
python python/tools/fake_board.py            # 직접 입력: p 1 3 R10k / r 1 3 / u 2 2 1700 / c / s / q
```

`fake_board.py`는 ESP32와 같은 메시지를 같은 포트로 보내요. Unity를 Play한 채로 돌리면 진짜 보드처럼 동작해요. 같은 PC에서 돌리면 `espAddress`를 `127.0.0.1`로 적으면 확실해요.

## 9. 버전

| 버전 | 바뀐 점 |
|---|---|
| 1 | 처음 버전. hello, place, remove, unknown, state + subscribe, unsubscribe, sync |

필드를 더할 때는 이름만 추가하고 기존 필드는 그대로 둬요. JsonUtility는 모르는 필드를 무시하니 옛 Unity 코드도 계속 돌아요.
