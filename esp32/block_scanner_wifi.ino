// block_scanner_wifi.ino
// 블럭 보드 (행 R1~R6 × 열 C1~C4) 스캐너 + Wi-Fi(UDP) 전송
// block_scanner_v3에 Wi-Fi를 더한 버전. 블럭 인식 방식과 전압 표는 v3와 같다.
//
// 전송 방식 (자세한 내용은 PROTOCOL.md)
//  - ESP32 → PC : UDP 5005번 포트로 JSON 한 개씩 (datagram 하나 = 메시지 하나)
//  - PC → ESP32 : UDP 5006번 포트로 {"type":"subscribe","port":5005} 를 2초마다 보내면
//                 ESP32가 그 PC로 직접(유니캐스트) 보낸다. 새로 붙은 PC에는 hello와 state를 바로 보낸다.
//  - 구독한 PC가 하나도 없으면 같은 네트워크 전체(브로드캐스트)로 보낸다.
//  - 10초 동안 subscribe가 안 오면 그 PC는 목록에서 뺀다.
//
// 시리얼 모니터(115200)에는 지금처럼 보기 편한 출력이 나온다. Wi-Fi 상태와 Unity 연결도 같이 보여 준다.

#include <Arduino.h>
#include <WiFi.h>
#include <WiFiUdp.h>

// ================================================================ 설정 (여기만 바꾸면 됨)
#define USE_MUX 1         // 0: MUX 없이 점퍼로 연결한 칸 하나만 (R1C1로 표시), 1: MUX로 24칸
#define USE_ADS1115 0     // 0: 노드를 GPIO34로 읽기, 1: ADS1115 A0로 읽기 (납땜 후)
#define SERIAL_HUMAN 1    // 1: 시리얼 모니터에 보기 편한 출력, 0: 시리얼에도 JSON (USB 선 + bridge.py로 쓸 때)
#define USE_WIFI 1        // 1: Wi-Fi로 보내기, 0: Wi-Fi 끄기
#define WIFI_AP_MODE 0    // 0: 있는 Wi-Fi(공유기, 휴대폰 핫스팟)에 접속
                          // 1: ESP32가 Wi-Fi "BlockBoard"를 직접 만들고, PC가 거기에 접속

// WIFI_AP_MODE 0일 때: 접속할 Wi-Fi. ESP32는 2.4GHz만 돼요 (5GHz 안 됨).
const char* WIFI_SSID = "YOUR_WIFI_NAME";
const char* WIFI_PASS = "YOUR_WIFI_PASSWORD";

// WIFI_AP_MODE 1일 때: ESP32가 만들 Wi-Fi. 비밀번호는 8자 이상.
const char* AP_SSID = "BlockBoard";
const char* AP_PASS = "blockboard";

const char* BOARD_ID = "board1";        // 보드가 여러 개일 때 구분용 이름
const uint16_t DATA_PORT = 5005;        // ESP32 → PC (Unity가 듣는 포트)
const uint16_t CTRL_PORT = 5006;        // PC → ESP32 (구독 요청)
const uint32_t SUB_TIMEOUT_MS = 10000;  // 이 시간 동안 subscribe가 없으면 연결 끊김으로 봄
const int MAX_SUBS = 4;                 // 동시에 받을 수 있는 PC 수

// ================================================================ 보드 설정 (v3와 같음)
constexpr int ROWS = 6;   // R1~R6
constexpr int COLS = 4;   // C1~C4

const uint8_t COL_CH[COLS] = {0, 1, 2, 3};          // C1~C4 → 구동 MUX C0~C3
const uint8_t ROW_CH[ROWS] = {5, 4, 3, 2, 1, 0};    // R1~R6 → 측정 MUX C5~C0 (행 선이 반대 순서로 꽂혀 있어서 뒤집음)

const int DRIVE_S[4] = {16, 17, 18, 19};   // 구동 MUX S0~S3 (SIG = 3V3, 열 테이프)
const int SENSE_S[4] = {32, 33, 25, 26};   // 측정 MUX S0~S3 (SIG = 노드, 행 테이프)
const int ADC_PIN = 34;                    // ADC1이라 Wi-Fi를 켜도 쓸 수 있음
const int I2C_SDA = 21;
const int I2C_SCL = 22;

const int SAMPLES = 8;
const int SETTLE_US = 300;
const int EMPTY_MV = 150;
const int MATCH_MV = 80;
const int STABLE_SCANS = 3;
const uint32_t SCAN_MS = 40;
const uint32_t STATE_MS = 1000;       // 전체 상태(state)를 보내는 간격
const uint32_t HEARTBEAT_MS = 10000;  // 시리얼: 변화 없을 때 한 줄 간격

struct BlockType {
  const char* name;
  int mv;
};

// 블럭 종류 표. 새 블럭은 R1C1에 놓고 "? 모름" 줄의 mV를 한 줄 추가.
// Wi-Fi를 켜면 ADC 값이 조금 흔들릴 수 있으니 처음에 한 번 확인.
const BlockType BLOCKS[] = {
  {"R3k3",  2101},   // 실측값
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
const int SCAN_ROWS = 1, SCAN_COLS = 1;
#endif

// ================================================================ 상태
const int8_t EMPTY = -1;
const int8_t UNKNOWN = -2;

int8_t stableId[ROWS][COLS];
int8_t candId[ROWS][COLS];
uint8_t candCount[ROWS][COLS];
int lastMv[ROWS][COLS];
uint32_t seqNo = 0;
uint32_t lastHumanPrint = 0;
char msg[640];

// ================================================================ 하드웨어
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

int nearestBlock(int mv) {
  int best = 0;
  for (int i = 1; i < NUM_BLOCKS; i++)
    if (abs(mv - BLOCKS[i].mv) < abs(mv - BLOCKS[best].mv)) best = i;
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

// ================================================================ Wi-Fi
#if USE_WIFI
WiFiUDP udp;
bool udpStarted = false;
bool wifiUp = false;
uint32_t lastWifiTry = 0;

struct Subscriber {
  bool used;
  IPAddress ip;
  uint16_t port;
  uint32_t lastSeen;
};
Subscriber subs[MAX_SUBS];

int subscriberCount() {
  int n = 0;
  for (int i = 0; i < MAX_SUBS; i++)
    if (subs[i].used) n++;
  return n;
}

IPAddress myIP() {
#if WIFI_AP_MODE
  return WiFi.softAPIP();
#else
  return WiFi.localIP();
#endif
}

IPAddress broadcastIP() {
  IPAddress ip = myIP();
#if WIFI_AP_MODE
  return IPAddress(ip[0], ip[1], ip[2], 255);   // ESP32 AP는 255.255.255.0
#else
  IPAddress m = WiFi.subnetMask();
  return IPAddress(ip[0] | (uint8_t)~m[0], ip[1] | (uint8_t)~m[1], ip[2] | (uint8_t)~m[2], ip[3] | (uint8_t)~m[3]);
#endif
}

void udpSendTo(const IPAddress& ip, uint16_t port, const char* json) {
  udp.beginPacket(ip, port);
  udp.write((const uint8_t*)json, strlen(json));
  udp.endPacket();
}

// target < 0: 구독한 PC 전부 (없으면 브로드캐스트), target >= 0: 그 PC에만
void udpSend(const char* json, int target) {
  if (!wifiUp || !udpStarted) return;
  if (target >= 0) {
    udpSendTo(subs[target].ip, subs[target].port, json);
    return;
  }
  if (subscriberCount() == 0) {
    udpSendTo(broadcastIP(), DATA_PORT, json);
    return;
  }
  for (int i = 0; i < MAX_SUBS; i++)
    if (subs[i].used) udpSendTo(subs[i].ip, subs[i].port, json);
}
#endif

// ================================================================ JSON 메시지
// JSON 한 개를 시리얼(SERIAL_HUMAN 0일 때)과 Wi-Fi로 보낸다. target: -1 = 모두
void emit(const char* json, int target) {
#if !SERIAL_HUMAN
  if (target < 0) Serial.println(json);
#endif
#if USE_WIFI
  udpSend(json, target);
#else
  (void)target;
#endif
}

void sendHello(int target) {
  snprintf(msg, sizeof(msg),
           "{\"type\":\"hello\",\"proto\":1,\"board\":\"%s\",\"rows\":%d,\"cols\":%d,\"seq\":%lu,\"ms\":%lu}",
           BOARD_ID, ROWS, COLS, (unsigned long)seqNo++, (unsigned long)millis());
  emit(msg, target);
}

void sendState(int target) {
  int n = snprintf(msg, sizeof(msg), "{\"type\":\"state\",\"board\":\"%s\",\"rows\":%d,\"cols\":%d,\"cells\":[",
                   BOARD_ID, ROWS, COLS);
  for (int r = 0; r < ROWS; r++) {
    for (int c = 0; c < COLS; c++) {
      bool last = (r == ROWS - 1 && c == COLS - 1);
      n += snprintf(msg + n, sizeof(msg) - n, "\"%s\"%s", nameOf(stableId[r][c]), last ? "" : ",");
    }
  }
  snprintf(msg + n, sizeof(msg) - n, "],\"seq\":%lu,\"ms\":%lu}", (unsigned long)seqNo++, (unsigned long)millis());
  emit(msg, target);
}

void sendEvent(int r, int c, int8_t oldId, int8_t newId, int mv) {
  unsigned long s = seqNo++;
  unsigned long t = millis();
  if (newId == EMPTY) {
    snprintf(msg, sizeof(msg),
             "{\"type\":\"remove\",\"row\":%d,\"col\":%d,\"cell\":\"R%dC%d\",\"id\":\"%s\",\"seq\":%lu,\"ms\":%lu}",
             r, c, r + 1, c + 1, nameOf(oldId), s, t);
  } else if (newId == UNKNOWN) {
    snprintf(msg, sizeof(msg),
             "{\"type\":\"unknown\",\"row\":%d,\"col\":%d,\"cell\":\"R%dC%d\",\"mv\":%d,\"seq\":%lu,\"ms\":%lu}",
             r, c, r + 1, c + 1, mv, s, t);
  } else {
    snprintf(msg, sizeof(msg),
             "{\"type\":\"place\",\"row\":%d,\"col\":%d,\"cell\":\"R%dC%d\",\"id\":\"%s\",\"mv\":%d,\"seq\":%lu,\"ms\":%lu}",
             r, c, r + 1, c + 1, BLOCKS[newId].name, mv, s, t);
  }
  emit(msg, -1);
}

// ================================================================ 시리얼: 보기 편한 출력
#if SERIAL_HUMAN
void printTime() {
  unsigned long t = millis();
  Serial.printf("[%6lu.%lu초] ", t / 1000, (t % 1000) / 100);
}

void printBoard() {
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

void humanChange(int r, int c, int8_t oldId, int8_t newId, int mv) {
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
  lastHumanPrint = millis();
}

void humanHeartbeat() {
  if (millis() - lastHumanPrint < HEARTBEAT_MS) return;
  printTime();
  Serial.printf("(변화 없음, 블럭 %d개", countBlocks());
  for (int r = 0; r < SCAN_ROWS; r++)
    for (int c = 0; c < SCAN_COLS; c++)
      if (stableId[r][c] != EMPTY) Serial.printf(", R%dC%d %s %d mV", r + 1, c + 1, nameOf(stableId[r][c]), lastMv[r][c]);
#if USE_WIFI
  if (wifiUp) Serial.printf(" | Wi-Fi %s, Unity %d대", myIP().toString().c_str(), subscriberCount());
  else Serial.print(" | Wi-Fi 연결 안 됨");
#endif
  Serial.print(")\n");
  lastHumanPrint = millis();
}

void humanBanner() {
  Serial.print("\n==============================================\n");
  Serial.print(" 블럭 보드 (Wi-Fi 버전)\n");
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
#if USE_WIFI
#if WIFI_AP_MODE
  Serial.printf(" Wi-Fi: ESP32가 \"%s\" 네트워크를 만들어요 (비밀번호 %s)\n", AP_SSID, AP_PASS);
#else
  Serial.printf(" Wi-Fi: \"%s\"에 접속 중...\n", WIFI_SSID);
#endif
  Serial.printf(" 보내는 곳: UDP %u번 포트 (구독은 %u번)\n", DATA_PORT, CTRL_PORT);
#else
  Serial.print(" Wi-Fi: 꺼짐\n");
#endif
  Serial.print(" 입력칸에 b = 보드 그림, v = 칸별 전압\n");
  Serial.print("==============================================\n");
  printBoard();
  lastHumanPrint = millis();
}

void humanInfo(const char* text) {
  printTime();
  Serial.println(text);
  lastHumanPrint = millis();
}

void handleCommand() {
  while (Serial.available() > 0) {
    int ch = Serial.read();
    if (ch == 'b' || ch == 'B') printBoard();
    else if (ch == 'v' || ch == 'V') printVolts();
  }
}
#else
void humanChange(int, int, int8_t, int8_t, int) {}
void humanHeartbeat() {}
void humanBanner() {}
void humanInfo(const char*) {}
void handleCommand() {}
#endif

// ================================================================ Wi-Fi 관리
#if USE_WIFI
void wifiStart() {
#if WIFI_AP_MODE
  WiFi.mode(WIFI_AP);
  WiFi.softAP(AP_SSID, AP_PASS);
  delay(100);
  wifiUp = true;
  udp.begin(CTRL_PORT);
  udpStarted = true;
  snprintf(msg, sizeof(msg), "Wi-Fi \"%s\" 만듦. PC를 이 Wi-Fi에 연결하세요. ESP32 주소 %s",
           AP_SSID, WiFi.softAPIP().toString().c_str());
  humanInfo(msg);
#else
  WiFi.mode(WIFI_STA);
  WiFi.setSleep(false);          // 지연을 줄임
  WiFi.setAutoReconnect(true);
  WiFi.begin(WIFI_SSID, WIFI_PASS);
  lastWifiTry = millis();
#endif
}

void addSubscriber(const IPAddress& ip, uint16_t port) {
  uint32_t now = millis();
  for (int i = 0; i < MAX_SUBS; i++) {
    if (subs[i].used && subs[i].ip == ip && subs[i].port == port) {
      subs[i].lastSeen = now;    // 이미 있음: 살아 있다는 신호만 갱신
      return;
    }
  }
  int slot = -1;
  for (int i = 0; i < MAX_SUBS; i++)
    if (!subs[i].used) { slot = i; break; }
  if (slot < 0) {                // 꽉 찼으면 가장 오래된 것을 바꿈
    slot = 0;
    for (int i = 1; i < MAX_SUBS; i++)
      if (subs[i].lastSeen < subs[slot].lastSeen) slot = i;
  }
  subs[slot].used = true;
  subs[slot].ip = ip;
  subs[slot].port = port;
  subs[slot].lastSeen = now;
  char line[96];
  snprintf(line, sizeof(line), "Unity 연결됨: %s:%u (%d대)", ip.toString().c_str(), port, subscriberCount());
  humanInfo(line);
  sendHello(slot);               // 새로 붙은 PC에 지금 보드 상태를 바로 보냄
  sendState(slot);
}

void handleControl() {
  if (!udpStarted) return;
  char buf[160];
  int len;
  while ((len = udp.parsePacket()) > 0) {
    int n = udp.read((uint8_t*)buf, sizeof(buf) - 1);
    if (n < 0) n = 0;
    buf[n] = 0;
    IPAddress from = udp.remoteIP();
    uint16_t port = DATA_PORT;
    const char* p = strstr(buf, "\"port\"");
    if (p) {
      p = strchr(p, ':');
      if (p) {
        int v = atoi(p + 1);
        if (v > 0 && v < 65536) port = (uint16_t)v;
      }
    }
    if (strstr(buf, "unsubscribe")) {
      for (int i = 0; i < MAX_SUBS; i++)
        if (subs[i].used && subs[i].ip == from && subs[i].port == port) subs[i].used = false;
      humanInfo("Unity 연결 해제 요청 받음");
    } else if (strstr(buf, "subscribe")) {
      addSubscriber(from, port);
    } else if (strstr(buf, "sync")) {
      sendState(-1);
    }
  }
}

void wifiLoop() {
#if !WIFI_AP_MODE
  bool up = (WiFi.status() == WL_CONNECTED);
  if (up && !wifiUp) {
    wifiUp = true;
    if (!udpStarted) {
      udp.begin(CTRL_PORT);
      udpStarted = true;
    }
    snprintf(msg, sizeof(msg), "Wi-Fi 연결됨: ESP32 주소 %s (Unity에 이 주소를 적어도 돼요)",
             WiFi.localIP().toString().c_str());
    humanInfo(msg);
    sendHello(-1);
    sendState(-1);
  } else if (!up && wifiUp) {
    wifiUp = false;
    humanInfo("Wi-Fi 끊김. 다시 연결 중...");
  }
  if (!up && millis() - lastWifiTry > 15000) {   // 처음 접속 실패나 오래 끊겼을 때 다시 시도
    lastWifiTry = millis();
    humanInfo("Wi-Fi 다시 접속 시도 (이름, 비밀번호, 2.4GHz인지 확인)");
    WiFi.disconnect();
    WiFi.begin(WIFI_SSID, WIFI_PASS);
  }
#endif
  handleControl();
  uint32_t now = millis();
  for (int i = 0; i < MAX_SUBS; i++) {
    if (subs[i].used && now - subs[i].lastSeen > SUB_TIMEOUT_MS) {
      subs[i].used = false;
      char line[96];
      snprintf(line, sizeof(line), "Unity 연결 끊김: %s (%d대 남음)", subs[i].ip.toString().c_str(), subscriberCount());
      humanInfo(line);
    }
  }
}
#endif

// ================================================================ 메인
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
      Serial.println("오류: ADS1115를 찾지 못했어요. 배선(VDD, GND, SDA 21, SCL 22, ADDR-GND)을 확인하세요.");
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
  humanBanner();
#if USE_WIFI
  for (int i = 0; i < MAX_SUBS; i++) subs[i].used = false;
  wifiStart();
#endif
  sendHello(-1);
}

void loop() {
  static uint32_t lastScan = 0;
  static uint32_t lastState = 0;
  uint32_t now = millis();

  if (now - lastScan >= SCAN_MS) {
    lastScan = now;
    bool changed = false;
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
          sendEvent(r, c, oldId, stableId[r][c], mv);
          humanChange(r, c, oldId, stableId[r][c], mv);
          changed = true;
        }
      }
    }
    if (changed) {        // 바뀌면 전체 상태도 바로 보냄 (이벤트 패킷이 빠져도 Unity가 맞출 수 있게)
      sendState(-1);
      lastState = now;
    }
  }

  if (now - lastState >= STATE_MS) {
    lastState = now;
    sendState(-1);
  }

#if USE_WIFI
  wifiLoop();
#endif
  handleCommand();
  humanHeartbeat();
}