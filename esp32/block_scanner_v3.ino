// block_scanner_v3.ino
// 실제 보드용 스캐너: 행 R1~R6 × 열 C1~C4 (24칸)
// ESP32 + CD74HC4067 2개 + (GPIO34 또는 ADS1115)
//
// 블럭 안 회로: 왼쪽 접점(열 테이프) → 다이오드 → 저항 → 아래쪽 접점(행 테이프)
// 2026-12 R1C1 시험으로 확인: 열(C) 테이프에 3V3을 주고 행(R) 테이프를 노드로 읽는 방향이 맞다.
//  - "구동 MUX" (SIG = 3V3)  : C0~C3 ← 열 테이프 C1~C4
//  - "측정 MUX" (SIG = 노드) : C0~C5 ← 행 테이프 R1~R6
//
// 출력은 두 가지 (HUMAN_OUTPUT으로 고름)
//  1) 보기 편한 모드 (HUMAN_OUTPUT 1): 아두이노 시리얼 모니터에서 사람이 읽기 좋게
//       [   12.3초] ▲ 놓음  R1C1  R10k   1389 mV (표 1387, 차이 +2)
//       [   15.8초] ▼ 뗌    R1C1  R10k   (지금 3 mV)
//     놓거나 뗄 때마다 보드 그림을 다시 그리고, 변화가 없으면 10초마다 한 줄만 찍는다.
//     시리얼 모니터 입력칸에 b를 보내면 보드 그림, v를 보내면 칸별 전압을 보여 준다.
//  2) Unity 모드 (HUMAN_OUTPUT 0): 한 줄에 JSON 하나 (bridge.py → Unity)
//       {"type":"hello","rows":6,"cols":4,"seq":0,"ms":312}
//       {"type":"place","row":0,"col":2,"cell":"R1C3","id":"R10k","mv":1389,"seq":7,"ms":5120}
//       {"type":"remove","row":0,"col":2,"cell":"R1C3","id":"R10k","seq":8,"ms":7300}
//       {"type":"unknown","row":0,"col":2,"cell":"R1C3","mv":1780,"seq":9,"ms":8000}
//       {"type":"state","rows":6,"cols":4,"cells":["","","R10k",...24개],"seq":10,"ms":9000}
//     row, col은 0부터 (row 0 = R1, col 0 = C1). cells 순서: R1의 C1~C4, R2의 C1~C4, ... R6.
//     빈 칸 "", 모르는 값 "?"

#include <Arduino.h>

// ---------------- 설정 (여기만 바꾸면 됨) ----------------
#define HUMAN_OUTPUT 1    // 1: 시리얼 모니터용 보기 편한 출력, 0: Unity(bridge.py)용 JSON
#define USE_MUX 1         // 0: MUX 없이 손으로 연결한 칸 하나만 (R1C1로 표시), 1: MUX로 24칸
#define USE_ADS1115 0     // 0: 노드를 GPIO34로 읽기, 1: ADS1115 A0로 읽기 (납땜 후)

constexpr int ROWS = 6;   // R1~R6
constexpr int COLS = 4;   // C1~C4

// 테이프가 MUX 몇 번 채널에 꽂혔는지. 시험에서 위치가 다르게 나오면 이 표만 고친다.
const uint8_t COL_CH[COLS] = {0, 1, 2, 3};          // C1~C4 → 구동 MUX C0~C3
const uint8_t ROW_CH[ROWS] = {5, 4, 3, 2, 1, 0};    // R1~R6 → 측정 MUX C5~C0 (행 선이 반대 순서로 꽂혀 있어서 뒤집음)

const int DRIVE_S[4] = {16, 17, 18, 19};   // 구동 MUX S0~S3 (SIG = 3V3, 열 테이프)
const int SENSE_S[4] = {32, 33, 25, 26};   // 측정 MUX S0~S3 (SIG = 노드, 행 테이프)
const int ADC_PIN = 34;
const int I2C_SDA = 21;
const int I2C_SCL = 22;

const int SAMPLES = 8;
const int SETTLE_US = 300;
const int EMPTY_MV = 150;        // 이보다 낮으면 빈 칸
const int MATCH_MV = 80;         // 표 값과 이만큼까지 차이 나도 같은 블럭으로 봄 (표 값 간격의 1/3 정도)
const int STABLE_SCANS = 3;      // 같은 값이 연속 3번 나와야 바뀐 걸로 인정 (흔들림 방지)
const uint32_t SCAN_MS = 40;
const uint32_t STATE_MS = 1000;      // Unity 모드: 전체 상태를 보내는 간격
const uint32_t HEARTBEAT_MS = 10000; // 보기 편한 모드: 변화 없을 때 "살아 있음" 한 줄 간격

// ---------------- 블럭 종류 표 ----------------
// R10k: 실제 블럭을 보드 R1C1에 놓고 GPIO34로 잰 값 (1387 mV, 2026-12).
// 나머지: R10k 실측값에 맞춰 1N4148 다이오드 모델로 계산한 값. 블럭마다 저항 오차(±5%)와
// 다이오드 차이로 ±30 mV 정도 달라질 수 있다. 블럭을 R1C1에 하나씩 놓고 "놓음" 줄의 mV로 고치면 가장 정확하다.
// MUX를 연결하거나 ADS1115로 바꾸면 값이 조금 달라지니 다시 잰다.
struct BlockType {
  const char* name;
  int mv;
};

const BlockType BLOCKS[] = {
  {"R3k3",  2101},   // 실측값 (새 블럭, 약 3.1kΩ로 계산됨. 색띠가 3kΩ면 이름만 "R3k"로)
  {"R4k7",  1878},   // 계산값
  {"R6k8",  1647},   // 계산값 (R1k 대신, 최종 8종)
  {"R10k",  1387},   // 실측값
  {"R15k",  1113},   // 계산값 (R2k2 대신, 최종 8종)
  {"R22k",   873},   // 계산값
  {"R47k",   495},   // 계산값
  {"R100k",  259},   // 계산값
};
const int NUM_BLOCKS = sizeof(BLOCKS) / sizeof(BLOCKS[0]);

#if USE_ADS1115
#include <Wire.h>
#include <Adafruit_ADS1X15.h>
Adafruit_ADS1115 ads;
#endif

#if USE_MUX
const int SCAN_ROWS = ROWS, SCAN_COLS = COLS;
#else
const int SCAN_ROWS = 1, SCAN_COLS = 1;   // 손으로 연결한 칸 하나 = R1C1로 표시
#endif

// ---------------- 상태 ----------------
const int8_t EMPTY = -1;
const int8_t UNKNOWN = -2;

int8_t stableId[ROWS][COLS];
int8_t candId[ROWS][COLS];
uint8_t candCount[ROWS][COLS];
int lastMv[ROWS][COLS];
uint32_t seqNo = 0;
uint32_t lastPrint = 0;

// ---------------- 하드웨어 ----------------
void selectCell(int r, int c) {
#if USE_MUX
  uint8_t d = COL_CH[c];
  uint8_t s = ROW_CH[r];
  for (int b = 0; b < 4; b++) {
    digitalWrite(DRIVE_S[b], (d >> b) & 1);
    digitalWrite(SENSE_S[b], (s >> b) & 1);
  }
  delayMicroseconds(SETTLE_US);
#else
  (void)r;
  (void)c;
#endif
}

int readMv() {
#if USE_ADS1115
  int16_t raw = ads.readADC_SingleEnded(0);
  return (int)(ads.computeVolts(raw) * 1000.0f);
#else
  uint32_t sum = 0;
  for (int i = 0; i < SAMPLES; i++) sum += analogReadMilliVolts(ADC_PIN);
  return (int)(sum / SAMPLES);
#endif
}

// ---------------- 판단 ----------------
int nearestBlock(int mv) {
  int best = 0;
  for (int i = 1; i < NUM_BLOCKS; i++) {
    if (abs(mv - BLOCKS[i].mv) < abs(mv - BLOCKS[best].mv)) best = i;
  }
  return best;
}

int8_t classify(int mv) {
  if (mv < EMPTY_MV) return EMPTY;
  int best = nearestBlock(mv);
  return (abs(mv - BLOCKS[best].mv) <= MATCH_MV) ? (int8_t)best : UNKNOWN;
}

const char* nameOf(int8_t id) {
  if (id == EMPTY) return "";
  if (id == UNKNOWN) return "?";
  return BLOCKS[id].name;
}

int countBlocks() {
  int n = 0;
  for (int r = 0; r < ROWS; r++)
    for (int c = 0; c < COLS; c++)
      if (stableId[r][c] != EMPTY) n++;
  return n;
}

// ================================================================ 보기 편한 출력
#if HUMAN_OUTPUT
void printTime() {
  unsigned long t = millis();
  Serial.printf("[%6lu.%lu초] ", t / 1000, (t % 1000) / 100);
}

void printBoard() {
  // 사용자 쪽에서 본 모습: R6이 위, R1이 아래(앞), C1이 왼쪽
  Serial.print("\n          C1      C2      C3      C4\n");
  for (int r = ROWS - 1; r >= 0; r--) {
    Serial.printf("   R%d   ", r + 1);
    for (int c = 0; c < COLS; c++) {
      const char* s = (stableId[r][c] == EMPTY) ? "." : nameOf(stableId[r][c]);
      Serial.printf(" %-7s", s);
    }
    Serial.print("\n");
  }
  int n = countBlocks();
  if (n == 0) Serial.print("   -> 보드가 비었어요 (블럭 0개)\n\n");
  else Serial.printf("   -> 블럭 %d개\n\n", n);
}

void printVolts() {
  Serial.print("\n지금 칸별 전압 (mV)\n          C1      C2      C3      C4\n");
  for (int r = ROWS - 1; r >= 0; r--) {
    Serial.printf("   R%d   ", r + 1);
    for (int c = 0; c < COLS; c++) {
      if (r < SCAN_ROWS && c < SCAN_COLS) {
        selectCell(r, c);
        Serial.printf(" %-7d", readMv());
      } else {
        Serial.print(" -      ");
      }
    }
    Serial.print("\n");
  }
  Serial.print("\n");
}

void sendHello() {
  Serial.print("\n==============================================\n");
  Serial.print(" 블럭 보드 v3 (보기 편한 모드)\n");
#if USE_MUX
  Serial.print(" MUX: 사용 (24칸)");
#else
  Serial.print(" MUX: 없음 (점퍼로 연결한 칸 하나를 R1C1로 표시)");
#endif
#if USE_ADS1115
  Serial.print("  |  읽기: ADS1115 A0\n");
#else
  Serial.print("  |  읽기: GPIO34\n");
#endif
  Serial.print(" 입력칸에 b = 보드 그림, v = 칸별 전압\n");
  Serial.print(" Unity로 보낼 때는 HUMAN_OUTPUT을 0으로 바꿔 업로드\n");
  Serial.print("==============================================\n");
  printBoard();
  lastPrint = millis();
}

void sendChange(int r, int c, int8_t oldId, int8_t newId, int mv) {
  printTime();
  if (newId == EMPTY) {
    if (oldId == UNKNOWN) Serial.printf("▼ 뗌    R%dC%d  (모르는 블럭)  (지금 %d mV)\n", r + 1, c + 1, mv);
    else Serial.printf("▼ 뗌    R%dC%d  %-6s (지금 %d mV)\n", r + 1, c + 1, BLOCKS[oldId].name, mv);
  } else if (newId == UNKNOWN) {
    int b = nearestBlock(mv);
    if (oldId != EMPTY) {
      Serial.printf("~ 바뀜  R%dC%d  %s -> 모르는 값\n", r + 1, c + 1, nameOf(oldId));
      printTime();
    }
    Serial.printf("? 모름  R%dC%d  %d mV  (표에 없는 값. 가장 가까운 %s %d mV, 차이 %+d)\n",
                  r + 1, c + 1, mv, BLOCKS[b].name, BLOCKS[b].mv, mv - BLOCKS[b].mv);
  } else {
    if (oldId != EMPTY) {
      Serial.printf("~ 바뀜  R%dC%d  %s -> %s\n", r + 1, c + 1, nameOf(oldId), BLOCKS[newId].name);
      printTime();
    }
    Serial.printf("▲ 놓음  R%dC%d  %-6s %d mV  (표 %d, 차이 %+d)\n",
                  r + 1, c + 1, BLOCKS[newId].name, mv, BLOCKS[newId].mv, mv - BLOCKS[newId].mv);
  }
  printBoard();
  lastPrint = millis();
}

void sendPeriodic() {
  if (millis() - lastPrint < HEARTBEAT_MS) return;
  printTime();
  int n = countBlocks();
  Serial.printf("(변화 없음, 블럭 %d개", n);
  // 블럭이 있으면 지금 전압도 같이 보여 준다 (표 값 고칠 때 참고)
  for (int r = 0; r < SCAN_ROWS; r++)
    for (int c = 0; c < SCAN_COLS; c++)
      if (stableId[r][c] != EMPTY) Serial.printf(", R%dC%d %s %d mV", r + 1, c + 1, nameOf(stableId[r][c]), lastMv[r][c]);
  Serial.print(")\n");
  lastPrint = millis();
}

void handleCommand() {
  while (Serial.available() > 0) {
    int ch = Serial.read();
    if (ch == 'b' || ch == 'B') printBoard();
    else if (ch == 'v' || ch == 'V') printVolts();
  }
}

// ================================================================ Unity(JSON) 출력
#else
void sendHello() {
  Serial.printf("{\"type\":\"hello\",\"rows\":%d,\"cols\":%d,\"seq\":%lu,\"ms\":%lu}\n",
                ROWS, COLS, (unsigned long)seqNo++, (unsigned long)millis());
}

void sendChange(int r, int c, int8_t oldId, int8_t newId, int mv) {
  unsigned long s = seqNo++;
  unsigned long t = millis();
  if (newId == EMPTY) {
    Serial.printf("{\"type\":\"remove\",\"row\":%d,\"col\":%d,\"cell\":\"R%dC%d\",\"id\":\"%s\",\"seq\":%lu,\"ms\":%lu}\n",
                  r, c, r + 1, c + 1, nameOf(oldId), s, t);
  } else if (newId == UNKNOWN) {
    Serial.printf("{\"type\":\"unknown\",\"row\":%d,\"col\":%d,\"cell\":\"R%dC%d\",\"mv\":%d,\"seq\":%lu,\"ms\":%lu}\n",
                  r, c, r + 1, c + 1, mv, s, t);
  } else {
    Serial.printf("{\"type\":\"place\",\"row\":%d,\"col\":%d,\"cell\":\"R%dC%d\",\"id\":\"%s\",\"mv\":%d,\"seq\":%lu,\"ms\":%lu}\n",
                  r, c, r + 1, c + 1, BLOCKS[newId].name, mv, s, t);
  }
}

void sendPeriodic() {
  static uint32_t lastState = 0;
  if (millis() - lastState < STATE_MS) return;
  lastState = millis();
  Serial.printf("{\"type\":\"state\",\"rows\":%d,\"cols\":%d,\"cells\":[", ROWS, COLS);
  for (int r = 0; r < ROWS; r++) {
    for (int c = 0; c < COLS; c++) {
      Serial.printf("\"%s\"", nameOf(stableId[r][c]));
      if (!(r == ROWS - 1 && c == COLS - 1)) Serial.print(",");
    }
  }
  Serial.printf("],\"seq\":%lu,\"ms\":%lu}\n", (unsigned long)seqNo++, (unsigned long)millis());
}

void handleCommand() {}
#endif

// ---------------- 메인 ----------------
void setup() {
  Serial.begin(115200);
#if USE_MUX
  for (int b = 0; b < 4; b++) {
    pinMode(DRIVE_S[b], OUTPUT);
    pinMode(SENSE_S[b], OUTPUT);
  }
#endif
#if USE_ADS1115
  Wire.begin(I2C_SDA, I2C_SCL);
  if (!ads.begin(0x48)) {
    while (1) {
#if HUMAN_OUTPUT
      Serial.println("오류: ADS1115를 찾지 못했어요. 배선(VDD, GND, SDA 21, SCL 22, ADDR-GND)을 확인하세요.");
#else
      Serial.println("{\"type\":\"error\",\"msg\":\"ADS1115 not found\"}");
#endif
      delay(1000);
    }
  }
  ads.setGain(GAIN_ONE);
  ads.setDataRate(RATE_ADS1115_860SPS);
#endif
  for (int r = 0; r < ROWS; r++) {
    for (int c = 0; c < COLS; c++) {
      stableId[r][c] = EMPTY;
      candId[r][c] = EMPTY;
      candCount[r][c] = 0;
      lastMv[r][c] = 0;
    }
  }
  delay(300);
  sendHello();
}

void loop() {
  static uint32_t lastScan = 0;
  uint32_t now = millis();

  if (now - lastScan >= SCAN_MS) {
    lastScan = now;
    for (int r = 0; r < SCAN_ROWS; r++) {
      for (int c = 0; c < SCAN_COLS; c++) {
        selectCell(r, c);
        int mv = readMv();
        lastMv[r][c] = mv;
        int8_t id = classify(mv);

        if (id == candId[r][c]) {
          if (candCount[r][c] < 255) candCount[r][c]++;
        } else {
          candId[r][c] = id;
          candCount[r][c] = 1;
        }

        if (candCount[r][c] >= STABLE_SCANS && candId[r][c] != stableId[r][c]) {
          int8_t oldId = stableId[r][c];
          stableId[r][c] = candId[r][c];
          sendChange(r, c, oldId, stableId[r][c], mv);
        }
      }
    }
  }

  handleCommand();
  sendPeriodic();
}