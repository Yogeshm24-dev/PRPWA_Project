/*
 * LiveCam ESP32-S3 Secured Gateway & Camera Firmware
 * ----------------------------------------------------------------
 * Modeled after esp-hosting's CSFP gateway architecture:
 * - Hosts a WPA2-PSK secured Wi-Fi SoftAP (default: LiveCam-Net / LiveCam@2026)
 * - Captive Portal DNS (* -> 192.168.4.1) + friendly domain (<domain>.lan & <domain>.local via mDNS)
 * - Dual-Host Transparent Reverse Proxy on Port 80:
 *     1) USB-Serial CSFP Tunnel (Windows Host App over COM port @ 921600 baud)
 *     2) Wi-Fi Station Host Registration (/esp-api/register)
 * - 8MB PSRAM Static Asset Cache for instant webpage loads
 * - Onboard ESP32-S3 Camera Capture (when sensor attached) + FT_CAM_FRAME preview push to Windows Host
 */

#include <WiFi.h>
#include <esp_wifi.h>
#include <esp_log.h>
#include <DNSServer.h>
#include <ESPmDNS.h>
#include <Preferences.h>
#include <esp_camera.h>
#include "img_converters.h"
#include <freertos/FreeRTOS.h>
#include <freertos/task.h>
#include <freertos/semphr.h>
#include "gateway_types.h"
#include "cam_user_config.h"
#include "camera_pins_s3.h"
#include "waste_pins.h"

// ============================================================================
// Configuration & Constants
// ============================================================================
static const uint32_t SERIAL_BAUD        = 921600;
static const uint16_t HTTP_PORT          = 80;
static const uint16_t DNS_PORT           = 53;
static const int      MAX_HTTP_WORKERS   = 6;
static const int      HTTP_QUEUE_LEN     = 24;
static const int      MAX_SERIAL_REQS    = 8;
static const int      MAX_WIFI_HOSTS     = 4;
static const int      MAX_CACHE_ENTRIES  = 24;
static const int      MAX_VIEWER_TOKENS  = 16;
static const size_t   MAX_CACHE_ITEM_SZ  = 2048 * 1024;
static const size_t   MAX_REQ_BODY_SZ    = 512 * 1024;
static const size_t   MAX_CAM_FRAME_SZ   = 384 * 1024;
static const uint32_t WIFI_HOST_TTL_MS   = 14000;
static const uint32_t SERIAL_HOST_TTL_MS = 15000;
static const uint32_t SERIAL_RESP_TMO_MS = 30000;

// CSFP (Frame Protocol matching esp-hosting + camera frames/controls)
static const uint8_t FRAME_MAGIC[4]    = { 0x43, 0x53, 0x46, 0x50 }; // "CSFP"
static const uint8_t FT_PING           = 0x01;
static const uint8_t FT_PONG           = 0x02;
static const uint8_t FT_HOST_HELLO     = 0x03;
static const uint8_t FT_HOST_BYE       = 0x04;
static const uint8_t FT_SET_WIFI       = 0x05;
static const uint8_t FT_GET_STATUS     = 0x06;
static const uint8_t FT_STATUS_EVENT   = 0x07;
static const uint8_t FT_SELECT_HOST    = 0x08;
static const uint8_t FT_HTTP_REQ       = 0x10;
static const uint8_t FT_HTTP_RES_START = 0x11;
static const uint8_t FT_HTTP_RES_CHUNK = 0x12;
static const uint8_t FT_HTTP_RES_END   = 0x13;
static const uint8_t FT_HTTP_RES_ABORT = 0x14;
static const uint8_t FT_CAM_FRAME      = 0x20;
static const uint8_t FT_CAM_CTRL       = 0x21;
static const uint8_t FT_CAM_TOKENS     = 0x22;
static const uint8_t FT_SENSOR_TELEMETRY = 0x30;
static const uint8_t FT_SORT_REQUEST   = 0x31;
static const uint8_t FT_SORT_COMMAND   = 0x32;
static const uint8_t FT_SORT_RESULT    = 0x33;
static const uint8_t FT_WASTE_CMD      = 0x34;

// ============================================================================
// Globals
// ============================================================================
Preferences prefs;
DNSServer dnsServer;
WiFiServer httpServer(HTTP_PORT, HTTP_QUEUE_LEN);
IPAddress apIP(192, 168, 4, 1);
IPAddress apNetmask(255, 255, 255, 0);

String apSsid     = "PRPWA_P";
String apPassword = "";
String hostDomain = "prpwa";

SemaphoreHandle_t stateMutex    = nullptr;
SemaphoreHandle_t serialTxMutex = nullptr;
QueueHandle_t     workerQueue   = nullptr;
SemaphoreHandle_t cacheMutex    = nullptr;
SemaphoreHandle_t camBufMutex   = nullptr;
SemaphoreHandle_t wasteMutex    = nullptr;
SemaphoreHandle_t sortDecisionSem = nullptr;
QueueHandle_t     wasteCmdQueue = nullptr;
SemaphoreHandle_t rgbMutex      = nullptr;

enum RgbLinkState {
  RGB_DISCONNECTED = 0, // Red blinking: dashboard & AI not connected
  RGB_CONNECTING   = 1, // Blue blinking: booting / handshake in progress
  RGB_CONNECTED    = 2  // Green solid: dashboard & AI connected
};

volatile uint32_t lastHostHandshakeMs = 0;
volatile bool     explicitHostStopped = false;

uint32_t nextReqId = 1;

HostEntry serialHost;
HostEntry wifiHosts[MAX_WIFI_HOSTS];
String    activeHostId = "";
String    cachedBuildId = "";

CacheEntry staticCache[MAX_CACHE_ENTRIES];
SerialReqSlot serialSlots[MAX_SERIAL_REQS];

// Camera Runtime State
bool      cameraReady        = false;
bool      cameraHardwareJpeg = true;
String    cameraError        = "";
String    cameraPinoutName   = "";
int       activeLedGpio      = -1;
uint16_t  cameraSensorPid    = 0;
bool      camCaptureEnabled = true;
String    camResolution     = "WIDE";
int       camQuality        = 12;
bool      camFlashOn        = false;
bool      tokensPinRequired = false;
String    allowedTokens[MAX_VIEWER_TOKENS];
int       allowedTokenCount = 0;

uint8_t*  latestCamBuf  = nullptr;
size_t    latestCamLen  = 0;
uint16_t  latestCamW    = 0;
uint16_t  latestCamH    = 0;
uint32_t  latestCamSeq  = 0;
volatile int activeSerialHttpCount = 0;

// Smart Waste Segregation Runtime State
enum WasteCmdType {
  WCMD_SORT_NOW = 1,
  WCMD_RAIN_BASELINE = 2,
  WCMD_JOG = 3,
  WCMD_SAVE_BIN = 4,
  WCMD_GOTO_BIN = 5,
  WCMD_LID = 6,
  WCMD_RESET_BINS = 7,
  WCMD_SET_MONITOR = 8,
  WCMD_STATUS = 9
};

struct WasteCommandMsg {
  WasteCmdType type;
  int arg;
};

int      wasteLidAngle    = WASTE_LID_CLOSED_ANGLE;
long     wasteStepNumber  = 0;
long     wasteCurrentPos  = 0;
long     wasteBinPos[3]   = { WASTE_DEFAULT_BIN_POS[0], WASTE_DEFAULT_BIN_POS[1], WASTE_DEFAULT_BIN_POS[2] };
int      wasteRainBase    = 4095;
int      wasteLastRainAo  = 4095;
bool     wasteLastRainDo  = false;
bool     wasteLastIr      = false;
bool     wasteLastProx    = false;
bool     wasteRainWasWet  = false;
bool     wasteMonitorOn   = false;
int      wasteActiveLed   = -1;
String   wasteStateStr    = "IDLE";
String   wasteActiveBin   = "DRY";
String   pendingSortReqId = "";
int      aiDecisionBin    = -1;
bool     sortAborted      = false;

// ============================================================================
// Memory & Cache Helpers
// ============================================================================
void* allocBuf(size_t sz) {
  if (sz == 0) return nullptr;
  if (psramFound()) {
    void* p = ps_malloc(sz);
    if (p) return p;
  }
  return malloc(sz);
}

void clearStaticCache() {
  if (!cacheMutex) return;
  xSemaphoreTake(cacheMutex, portMAX_DELAY);
  for (int i = 0; i < MAX_CACHE_ENTRIES; i++) {
    if (staticCache[i].used) {
      if (staticCache[i].data) free(staticCache[i].data);
      staticCache[i].used = false;
      staticCache[i].data = nullptr;
      staticCache[i].size = 0;
      staticCache[i].key = "";
    }
  }
  xSemaphoreGive(cacheMutex);
}

bool isCacheableStaticPath(const String& path) {
  if (path.indexOf("/api/") >= 0) return false;
  if (path.startsWith("/esp-api/") || path.startsWith("/_")) return false;
  if (path == "/" || path == "/index.html" || path == "/style.css" ||
      path == "/app.js" || path == "/favicon.svg" || path.startsWith("/assets/")) {
    return true;
  }
  return false;
}

// ============================================================================
// Serial Multiplexed Request Slots
// ============================================================================
void initSerialSlots() {
  for (int i = 0; i < MAX_SERIAL_REQS; i++) {
    serialSlots[i].active    = false;
    serialSlots[i].reqId     = 0;
    serialSlots[i].mutex     = xSemaphoreCreateMutex();
    serialSlots[i].headerSem = xSemaphoreCreateBinary();
    serialSlots[i].dataSem   = xSemaphoreCreateCounting(2048, 0);
    serialSlots[i].head      = nullptr;
    serialSlots[i].tail      = nullptr;
  }
}

void resetSlot(SerialReqSlot* s) {
  xSemaphoreTake(s->mutex, portMAX_DELAY);
  SerialChunk* cur = s->head;
  while (cur) {
    SerialChunk* nxt = cur->next;
    if (cur->data) free(cur->data);
    free(cur);
    cur = nxt;
  }
  s->head = nullptr;
  s->tail = nullptr;
  s->queuedBytes = 0;
  s->headerReady = false;
  s->ended = false;
  s->aborted = false;
  s->statusCode = 502;
  s->totalBodyLen = 0xFFFFFFFF;
  s->contentType = "application/octet-stream";
  s->contentEncoding = "";
  s->cacheControl = "";
  s->etag = "";
  xSemaphoreTake(s->headerSem, 0);
  while (xSemaphoreTake(s->dataSem, 0) == pdTRUE) {}
  xSemaphoreGive(s->mutex);
}

SerialReqSlot* allocSerialSlot(uint32_t reqId) {
  xSemaphoreTake(stateMutex, portMAX_DELAY);
  SerialReqSlot* found = nullptr;
  for (int i = 0; i < MAX_SERIAL_REQS; i++) {
    if (!serialSlots[i].active) {
      serialSlots[i].active = true;
      serialSlots[i].reqId  = reqId;
      found = &serialSlots[i];
      break;
    }
  }
  xSemaphoreGive(stateMutex);
  if (found) resetSlot(found);
  return found;
}

void releaseSerialSlot(SerialReqSlot* s) {
  if (!s) return;
  resetSlot(s);
  xSemaphoreTake(stateMutex, portMAX_DELAY);
  s->active = false;
  s->reqId  = 0;
  xSemaphoreGive(stateMutex);
}

SerialReqSlot* findSerialSlot(uint32_t reqId) {
  xSemaphoreTake(stateMutex, portMAX_DELAY);
  SerialReqSlot* found = nullptr;
  for (int i = 0; i < MAX_SERIAL_REQS; i++) {
    if (serialSlots[i].active && serialSlots[i].reqId == reqId) {
      found = &serialSlots[i];
      break;
    }
  }
  xSemaphoreGive(stateMutex);
  return found;
}

// ============================================================================
// Minimal JSON Helpers
// ============================================================================
String jsonEscape(const String& in) {
  String out;
  out.reserve(in.length() + 8);
  for (size_t i = 0; i < in.length(); i++) {
    char c = in[i];
    if (c == '\\') out += "\\\\";
    else if (c == '"') out += "\\\"";
    else if (c == '\n') out += "\\n";
    else if (c == '\r') out += "\\r";
    else if (c == '\t') out += "\\t";
    else if ((uint8_t)c >= 0x20) out += c;
  }
  return out;
}

String extractJsonString(const String& json, const char* key, const String& defVal = "") {
  String pat = String("\"") + key + "\"";
  int idx = json.indexOf(pat);
  if (idx < 0) return defVal;
  int colon = json.indexOf(':', idx + pat.length());
  if (colon < 0) return defVal;
  int i = colon + 1;
  while (i < (int)json.length() && (json[i] == ' ' || json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
  if (i >= (int)json.length() || json[i] != '"') return defVal;
  i++;
  String out;
  while (i < (int)json.length()) {
    char c = json[i++];
    if (c == '"') break;
    if (c == '\\' && i < (int)json.length()) {
      char esc = json[i++];
      if (esc == 'n') out += '\n';
      else if (esc == 'r') out += '\r';
      else if (esc == 't') out += '\t';
      else out += esc;
    } else {
      out += c;
    }
  }
  return out;
}

int extractJsonInt(const String& json, const char* key, int defVal = 0) {
  String pat = String("\"") + key + "\"";
  int idx = json.indexOf(pat);
  if (idx < 0) return defVal;
  int colon = json.indexOf(':', idx + pat.length());
  if (colon < 0) return defVal;
  int i = colon + 1;
  while (i < (int)json.length() && (json[i] == ' ' || json[i] == '\t')) i++;
  if (i >= (int)json.length()) return defVal;
  int start = i;
  if (json[i] == '-') i++;
  while (i < (int)json.length() && isDigit(json[i])) i++;
  if (i == start) return defVal;
  return json.substring(start, i).toInt();
}

bool extractJsonBool(const String& json, const char* key, bool defVal = false) {
  String pat = String("\"") + key + "\"";
  int idx = json.indexOf(pat);
  if (idx < 0) return defVal;
  int colon = json.indexOf(':', idx + pat.length());
  if (colon < 0) return defVal;
  int i = colon + 1;
  while (i < (int)json.length() && (json[i] == ' ' || json[i] == '\t')) i++;
  if (json.substring(i, i + 4) == "true") return true;
  if (json.substring(i, i + 5) == "false") return false;
  return defVal;
}

// ============================================================================
// CRC-16/CCITT-FALSE & CSFP Frame Writer
// ============================================================================
uint16_t crc16Update(uint16_t crc, const uint8_t* data, size_t len) {
  for (size_t i = 0; i < len; i++) {
    crc ^= (uint16_t)data[i] << 8;
    for (int b = 0; b < 8; b++) {
      if (crc & 0x8000) crc = (crc << 1) ^ 0x1021;
      else crc <<= 1;
    }
  }
  return crc;
}

bool sendFrameTwoParts(uint8_t type, const uint8_t* part1, uint32_t len1, const uint8_t* part2, uint32_t len2) {
  if (!serialTxMutex) return false;
  uint32_t totalLen = len1 + len2;
  uint8_t hdr[9];
  memcpy(hdr, FRAME_MAGIC, 4);
  hdr[4] = type;
  hdr[5] = (uint8_t)(totalLen & 0xFF);
  hdr[6] = (uint8_t)((totalLen >> 8) & 0xFF);
  hdr[7] = (uint8_t)((totalLen >> 16) & 0xFF);
  hdr[8] = (uint8_t)((totalLen >> 24) & 0xFF);

  uint16_t crc = 0xFFFF;
  crc = crc16Update(crc, &hdr[4], 5);
  if (len1 > 0 && part1 != nullptr) crc = crc16Update(crc, part1, len1);
  if (len2 > 0 && part2 != nullptr) crc = crc16Update(crc, part2, len2);
  uint8_t trailer[2] = { (uint8_t)(crc & 0xFF), (uint8_t)((crc >> 8) & 0xFF) };

  xSemaphoreTake(serialTxMutex, portMAX_DELAY);
  Serial.write(hdr, 9);
  if (len1 > 0 && part1 != nullptr) {
    Serial.write(part1, len1);
  }
  if (len2 > 0 && part2 != nullptr) {
    size_t sent = 0;
    while (sent < len2) {
      size_t chunk = min((size_t)4096, (size_t)(len2 - sent));
      sent += Serial.write(part2 + sent, chunk);
    }
  }
  Serial.write(trailer, 2);
  Serial.flush();
  xSemaphoreGive(serialTxMutex);
  return true;
}

bool sendFrame(uint8_t type, const uint8_t* payload, uint32_t len) {
  return sendFrameTwoParts(type, payload, len, nullptr, 0);
}

bool sendFrameStr(uint8_t type, const String& str) {
  return sendFrame(type, (const uint8_t*)str.c_str(), str.length());
}

// ============================================================================
// Camera Sensor Initialization & Control
// ============================================================================
framesize_t parseFrameSize(const String& res) {
  if (res == "QQVGA") return FRAMESIZE_QQVGA;
  if (res == "QVGA") return FRAMESIZE_QVGA;
  if (res == "HVGA") return FRAMESIZE_HVGA;
  if (res == "VGA") return FRAMESIZE_VGA;
  if (res == "SVGA" || res == "WIDE") return FRAMESIZE_SVGA;
  return FRAMESIZE_SVGA;
}

void pulseI2cBusClear(int sdaPin, int sclPin) {
  if (sdaPin < 0 || sclPin < 0) return;
  // Never disturb ESP32-S3 OPI PSRAM / Flash SPI GPIOs (33-37).
  if ((sdaPin >= 33 && sdaPin <= 37) || (sclPin >= 33 && sclPin <= 37)) return;

  pinMode(sdaPin, INPUT_PULLUP);
  pinMode(sclPin, OUTPUT_OPEN_DRAIN);
  digitalWrite(sclPin, HIGH);
  delayMicroseconds(10);
  for (int i = 0; i < 16; i++) {
    digitalWrite(sclPin, LOW);
    delayMicroseconds(10);
    digitalWrite(sclPin, HIGH);
    delayMicroseconds(10);
  }
  pinMode(sclPin, INPUT_PULLUP);
  delay(5);
}

bool tryInitWithPreset(const S3CamPinPreset& p, esp_err_t& outErr) {
  if (p.led >= 0) {
    pinMode(p.led, OUTPUT);
    digitalWrite(p.led, LOW);
  }

  pulseI2cBusClear(p.siod, p.sioc);

  pixformat_t tryFormats[] = { PIXFORMAT_JPEG, PIXFORMAT_RGB565, PIXFORMAT_YUV422 };
  bool initialized = false;
  pixformat_t chosenFmt = PIXFORMAT_JPEG;

  for (int f = 0; f < 3; f++) {
    camera_config_t config = {};
    config.ledc_channel     = LEDC_CHANNEL_0;
    config.ledc_timer       = LEDC_TIMER_0;
    config.pin_d0           = p.y2;
    config.pin_d1           = p.y3;
    config.pin_d2           = p.y4;
    config.pin_d3           = p.y5;
    config.pin_d4           = p.y6;
    config.pin_d5           = p.y7;
    config.pin_d6           = p.y8;
    config.pin_d7           = p.y9;
    config.pin_xclk         = p.xclk;
    config.pin_pclk         = p.pclk;
    config.pin_vsync        = p.vsync;
    config.pin_href         = p.href;
    config.pin_sccb_sda     = p.siod;
    config.pin_sccb_scl     = p.sioc;
    config.pin_pwdn         = p.pwdn;
    config.pin_reset        = p.reset;
    // Use 10 MHz even on the JPEG probe: avoids 20 MHz SCCB bus lockups on GC2145 sensors.
    config.xclk_freq_hz     = (tryFormats[f] == PIXFORMAT_JPEG) ? 10000000 : 8000000;
    config.pixel_format     = tryFormats[f];
    config.sccb_i2c_port    = 0;
    config.jpeg_buffer_size = 0;

    if (psramFound()) {
      config.frame_size   = (tryFormats[f] == PIXFORMAT_JPEG) ? FRAMESIZE_VGA : FRAMESIZE_SVGA;
      config.jpeg_quality = 12;
      config.fb_count     = 2;
      config.fb_location  = CAMERA_FB_IN_PSRAM;
      config.grab_mode    = CAMERA_GRAB_LATEST;
    } else {
      config.frame_size   = FRAMESIZE_QVGA;
      config.jpeg_quality = 14;
      config.fb_count     = 1;
      config.fb_location  = CAMERA_FB_IN_DRAM;
      config.grab_mode    = CAMERA_GRAB_WHEN_EMPTY;
    }

    outErr = esp_camera_init(&config);
    if (outErr == ESP_OK) {
      chosenFmt = tryFormats[f];
      initialized = true;
      break;
    }

    esp_camera_deinit();
    // Skip remaining pixel formats on this pinout only if no SCCB sensor responded at all.
    if (outErr == ESP_ERR_NOT_FOUND) {
      return false;
    }
    pulseI2cBusClear(p.siod, p.sioc);
    delay(25);
  }

  if (!initialized) {
    return false;
  }

  cameraHardwareJpeg = (chosenFmt == PIXFORMAT_JPEG);
  sensor_t* s = esp_camera_sensor_get();
  if (s != nullptr) {
    cameraSensorPid = s->id.PID;
    if (p.vflip) {
      s->set_vflip(s, 1);
    }
    if (s->id.PID == OV3660_PID) {
      s->set_vflip(s, 1);
      s->set_brightness(s, 1);
      s->set_saturation(s, -2);
    }
    framesize_t targetFs = psramFound() ? parseFrameSize(camResolution) : FRAMESIZE_QVGA;
    s->set_framesize(s, targetFs);
    s->set_quality(s, camQuality);
    if (s->set_lenc) s->set_lenc(s, 1);
    if (s->set_bpc) s->set_bpc(s, 1);
    if (s->set_wpc) s->set_wpc(s, 1);
  }
  activeLedGpio    = p.led;
  cameraPinoutName = p.name;
  return true;
}

void initOnboardCamera() {
  esp_err_t lastErr = ESP_FAIL;
  esp_err_t nonNotFoundErr = ESP_OK;
  size_t count = sizeof(S3_TRY_LIST) / sizeof(S3_TRY_LIST[0]);
  for (size_t i = 0; i < count; i++) {
    if (tryInitWithPreset(*S3_TRY_LIST[i], lastErr)) {
      cameraReady = true;
      cameraError = "";
      return;
    }
    if (lastErr != ESP_ERR_NOT_FOUND && nonNotFoundErr == ESP_OK) {
      nonNotFoundErr = lastErr;
    }
    delay(30);
  }

  esp_err_t reportErr = (nonNotFoundErr != ESP_OK) ? nonNotFoundErr : lastErr;
  cameraReady = false;
  char hexBuf[16];
  snprintf(hexBuf, sizeof(hexBuf), "0x%x", (unsigned int)reportErr);
  cameraError = String("esp_camera_init failed (") + hexBuf + ")";
}

void applyCameraControlJson(const String& json) {
  bool nextEnabled = extractJsonBool(json, "enabled", camCaptureEnabled);
  String nextRes   = extractJsonString(json, "resolution", camResolution);
  int nextQual     = extractJsonInt(json, "quality", camQuality);
  bool nextFlash   = extractJsonBool(json, "flash", camFlashOn);

  camCaptureEnabled = nextEnabled;
  camResolution     = nextRes;
  camQuality        = constrain(nextQual, 6, 45);
  camFlashOn        = nextFlash;

  if (activeLedGpio >= 0) {
    digitalWrite(activeLedGpio, camFlashOn ? HIGH : LOW);
  }

  if (cameraReady) {
    sensor_t* s = esp_camera_sensor_get();
    if (s != nullptr) {
      framesize_t fs = parseFrameSize(camResolution);
      if (!psramFound() && (fs == FRAMESIZE_SVGA || fs == FRAMESIZE_VGA)) {
        fs = FRAMESIZE_QVGA;
      }
      s->set_framesize(s, fs);
      s->set_quality(s, camQuality);
    }
  }
}

void applyAllowedTokensJson(const String& json) {
  xSemaphoreTake(stateMutex, portMAX_DELAY);
  tokensPinRequired = extractJsonBool(json, "pinProtected", false);
  allowedTokenCount = 0;

  int arrIdx = json.indexOf("\"tokens\"");
  if (arrIdx >= 0) {
    int lb = json.indexOf('[', arrIdx);
    int rb = json.indexOf(']', lb);
    if (lb >= 0 && rb > lb) {
      int pos = lb + 1;
      while (pos < rb && allowedTokenCount < MAX_VIEWER_TOKENS) {
        int q1 = json.indexOf('"', pos);
        if (q1 < 0 || q1 >= rb) break;
        int q2 = json.indexOf('"', q1 + 1);
        if (q2 < 0 || q2 >= rb) break;
        String tok = json.substring(q1 + 1, q2);
        if (tok.length() > 0) {
          allowedTokens[allowedTokenCount++] = tok;
        }
        pos = q2 + 1;
      }
    }
  }
  xSemaphoreGive(stateMutex);
}

bool isViewerAuthorized(const ParsedHttpReq& req) {
  xSemaphoreTake(stateMutex, portMAX_DELAY);
  bool required = tokensPinRequired;
  if (!required) {
    xSemaphoreGive(stateMutex);
    return true;
  }

  String tok = "";
  if (req.authorization.startsWith("Bearer ")) {
    tok = req.authorization.substring(7);
    tok.trim();
  } else {
    int tIdx = req.path.indexOf("token=");
    if (tIdx >= 0) {
      int amp = req.path.indexOf('&', tIdx + 6);
      tok = amp >= 0 ? req.path.substring(tIdx + 6, amp) : req.path.substring(tIdx + 6);
    }
  }

  bool ok = false;
  if (tok.length() > 0) {
    for (int i = 0; i < allowedTokenCount; i++) {
      if (allowedTokens[i] == tok) {
        ok = true;
        break;
      }
    }
  }
  xSemaphoreGive(stateMutex);
  return ok;
}

// ============================================================================
// Status Builder & Host Selection
// ============================================================================
void pruneExpiredHostsLocked() {
  uint32_t now = millis();
  if (serialHost.online && (now - serialHost.lastSeenMs > SERIAL_HOST_TTL_MS)) {
    serialHost.online = false;
  }
  for (int i = 0; i < MAX_WIFI_HOSTS; i++) {
    if (wifiHosts[i].online && (now - wifiHosts[i].lastSeenMs > WIFI_HOST_TTL_MS)) {
      wifiHosts[i].online = false;
    }
  }
  bool activeValid = false;
  if (activeHostId.length() > 0) {
    if (serialHost.online && serialHost.hostId == activeHostId) activeValid = true;
    for (int i = 0; i < MAX_WIFI_HOSTS; i++) {
      if (wifiHosts[i].online && wifiHosts[i].hostId == activeHostId) activeValid = true;
    }
  }
  if (!activeValid) {
    activeHostId = "";
    if (serialHost.online) {
      activeHostId = serialHost.hostId;
    } else {
      for (int i = 0; i < MAX_WIFI_HOSTS; i++) {
        if (wifiHosts[i].online) {
          activeHostId = wifiHosts[i].hostId;
          break;
        }
      }
    }
  }
}

#include "waste_controller.h"

String buildStatusJson(bool includeCredentials) {
  xSemaphoreTake(stateMutex, portMAX_DELAY);
  pruneExpiredHostsLocked();
  int stations = WiFi.softAPgetStationNum();

  String j = "{";
  j += "\"device\":\"ESP32-S3-CamGateway\",";
  j += "\"product\":\"PRPWA Smart Waste AI Host\",";
  j += "\"ssid\":\"PRPWA_P\",";
  j += "\"ip\":\"" + apIP.toString() + "\",";
  j += "\"domain\":\"" + jsonEscape(hostDomain) + "\",";
  j += "\"domainUrl\":\"http://" + jsonEscape(hostDomain) + ".lan\",";
  j += "\"mdns\":\"" + jsonEscape(hostDomain) + ".local\",";
  j += "\"stationCount\":" + String(stations) + ",";
  j += "\"activeHostId\":\"" + jsonEscape(activeHostId) + "\",";
  j += "\"cameraReady\":" + String(cameraReady ? "true" : "false") + ",";
  j += "\"cameraHardwareJpeg\":" + String(cameraHardwareJpeg ? "true" : "false") + ",";
  j += "\"cameraPinout\":\"" + jsonEscape(cameraPinoutName) + "\",";
  j += "\"cameraSensorPid\":" + String(cameraSensorPid) + ",";
  j += "\"cameraError\":\"" + jsonEscape(cameraError) + "\",";
  j += "\"freeHeap\":" + String(ESP.getFreeHeap()) + ",";
  j += "\"freePsram\":" + String(ESP.getFreePsram()) + ",";
  j += "\"waste\":" + buildWasteTelemetryJson() + ",";
  j += "\"hosts\":[";

  bool first = true;
  auto appendHost = [&](const HostEntry& h) {
    if (!h.online) return;
    if (!first) j += ",";
    first = false;
    j += "{";
    j += "\"hostId\":\"" + jsonEscape(h.hostId) + "\",";
    j += "\"name\":\"" + jsonEscape(h.name) + "\",";
    j += "\"platform\":\"" + jsonEscape(h.platform) + "\",";
    j += "\"transport\":\"" + String(h.isSerial ? "usb-serial" : "wifi") + "\",";
    j += "\"ip\":\"" + jsonEscape(h.ip) + "\",";
    j += "\"port\":" + String(h.port) + ",";
    j += "\"routeSlug\":\"" + jsonEscape(h.routeSlug) + "\",";
    j += "\"sourceMode\":\"" + jsonEscape(h.sourceMode) + "\",";
    j += "\"streamActive\":" + String(h.streamActive ? "true" : "false") + ",";
    j += "\"pinProtected\":" + String(h.pinProtected ? "true" : "false") + ",";
    j += "\"active\":" + String(activeHostId == h.hostId ? "true" : "false");
    j += "}";
  };

  appendHost(serialHost);
  for (int i = 0; i < MAX_WIFI_HOSTS; i++) appendHost(wifiHosts[i]);

  j += "]}";
  xSemaphoreGive(stateMutex);
  return j;
}

bool hasOnlineDashboardHostLocked() {
  if (serialHost.online) return true;
  for (int i = 0; i < MAX_WIFI_HOSTS; i++) {
    if (wifiHosts[i].online) return true;
  }
  return false;
}

RgbLinkState determineRgbLinkState() {
  bool connected = false;
  xSemaphoreTake(stateMutex, portMAX_DELAY);
  pruneExpiredHostsLocked();
  connected = hasOnlineDashboardHostLocked();
  xSemaphoreGive(stateMutex);

  if (connected) return RGB_CONNECTED;
  if (explicitHostStopped) return RGB_DISCONNECTED;

  uint32_t now = millis();
  if (now < 6000UL) return RGB_CONNECTING;
  if (lastHostHandshakeMs != 0 && (now - lastHostHandshakeMs) < 7000UL) {
    return RGB_CONNECTING;
  }
  return RGB_DISCONNECTED;
}

void writeStatusRgbColor(uint8_t r, uint8_t g, uint8_t b) {
  if (!rgbMutex) {
    rgbLedWrite(WASTE_RGB_LED_PIN, r, g, b);
    return;
  }
  xSemaphoreTake(rgbMutex, portMAX_DELAY);
  rgbLedWrite(WASTE_RGB_LED_PIN, r, g, b);
  xSemaphoreGive(rgbMutex);
}

void rgbStatusTask(void* param) {
  int lastState = -1;
  bool lastBlinkOn = false;
  uint32_t lastGreenRefreshMs = 0;

  while (true) {
    RgbLinkState state = determineRgbLinkState();
    uint32_t now = millis();
    bool blinkOn = true;

    if (state == RGB_CONNECTING) {
      blinkOn = ((now / 250UL) % 2UL) == 0;
    } else if (state == RGB_DISCONNECTED) {
      blinkOn = ((now / 450UL) % 2UL) == 0;
    }

    bool needsUpdate = ((int)state != lastState) ||
                       (blinkOn != lastBlinkOn) ||
                       (state == RGB_CONNECTED && (now - lastGreenRefreshMs >= 2000UL));

    if (needsUpdate) {
      if (state == RGB_CONNECTED) {
        writeStatusRgbColor(0, 64, 0);   // Solid Green
        lastGreenRefreshMs = now;
      } else if (state == RGB_CONNECTING) {
        writeStatusRgbColor(0, 0, blinkOn ? 72 : 0); // Blinking Blue
      } else {
        writeStatusRgbColor(blinkOn ? 72 : 0, 0, 0); // Blinking Red
      }
      lastState = (int)state;
      lastBlinkOn = blinkOn;
    }

    vTaskDelay(pdMS_TO_TICKS(80));
  }
}

void pushStatusOverSerial() {
  sendFrameStr(FT_STATUS_EVENT, buildStatusJson(true));
}

bool getActiveHost(HostEntry& out) {
  xSemaphoreTake(stateMutex, portMAX_DELAY);
  pruneExpiredHostsLocked();
  bool found = false;
  if (serialHost.online && serialHost.hostId == activeHostId) {
    out = serialHost;
    found = true;
  } else {
    for (int i = 0; i < MAX_WIFI_HOSTS; i++) {
      if (wifiHosts[i].online && wifiHosts[i].hostId == activeHostId) {
        out = wifiHosts[i];
        found = true;
        break;
      }
    }
  }
  xSemaphoreGive(stateMutex);
  return found;
}

// ============================================================================
// Wi-Fi SoftAP & Domain Setup
// ============================================================================
void startSecuredSoftAP() {
  WiFi.mode(WIFI_AP);
  WiFi.softAPConfig(apIP, apIP, apNetmask);
  // Open Public Wi-Fi AP named PRPWA_P (no password, up to 10 clients)
  WiFi.softAP("PRPWA_P", nullptr, 6, 0, 10);
  esp_wifi_set_ps(WIFI_PS_NONE);
  delay(100);
}

String sanitizeDomain(const String& raw) {
  String s = raw;
  s.trim();
  s.toLowerCase();
  if (s.endsWith(".local")) s = s.substring(0, s.length() - 6);
  if (s.endsWith(".lan")) s = s.substring(0, s.length() - 4);
  String out = "";
  for (size_t i = 0; i < s.length() && out.length() < 24; i++) {
    char c = s[i];
    if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-') {
      out += c;
    }
  }
  while (out.startsWith("-")) out = out.substring(1);
  while (out.endsWith("-")) out = out.substring(0, out.length() - 1);
  return out.length() > 0 ? out : String("prpwa");
}

void applyDomain(const String& rawDomain) {
  String clean = sanitizeDomain(rawDomain);
  if (clean == hostDomain) return;
  hostDomain = clean;
  prefs.begin("livecam", false);
  prefs.putString("domain", hostDomain);
  prefs.end();
  MDNS.end();
  MDNS.begin(hostDomain.c_str());
  MDNS.addService("http", "tcp", HTTP_PORT);
}

// ============================================================================
// Serial Frame Receiver Task
// ============================================================================
bool serialReadExact(uint8_t* buf, size_t len, uint32_t timeoutMs) {
  size_t got = 0;
  uint32_t start = millis();
  while (got < len) {
    int avail = Serial.available();
    if (avail > 0) {
      size_t n = Serial.readBytes(buf + got, min((size_t)avail, len - got));
      got += n;
      start = millis();
    } else {
      if (millis() - start > timeoutMs) return false;
      vTaskDelay(1);
    }
  }
  return true;
}

void handleIncomingFrame(uint8_t type, uint8_t* payload, uint32_t len) {
  switch (type) {
    case FT_PING: {
      explicitHostStopped = false;
      lastHostHandshakeMs = millis();
      sendFrameStr(FT_PONG, buildStatusJson(true));
      break;
    }

    case FT_GET_STATUS: {
      pushStatusOverSerial();
      break;
    }

    case FT_HOST_HELLO: {
      explicitHostStopped = false;
      lastHostHandshakeMs = millis();
      String json((char*)payload, len);
      String hId    = extractJsonString(json, "hostId", "windows-usb");
      String name   = extractJsonString(json, "name", "Windows Host");
      String plat   = extractJsonString(json, "platform", "windows");
      String slug   = extractJsonString(json, "routeSlug", "live");
      String src    = extractJsonString(json, "sourceMode", "esp32");
      String dom    = extractJsonString(json, "domain", "");
      String bId    = extractJsonString(json, "buildId", "v1");
      int    port   = extractJsonInt(json, "port", 1988);
      bool   pinP   = extractJsonBool(json, "pinProtected", false);
      bool   strm   = extractJsonBool(json, "streamActive", true);
      bool   pref   = extractJsonBool(json, "preferActive", false);

      if (dom.length() > 0) applyDomain(dom);

      bool buildChanged = false;
      xSemaphoreTake(stateMutex, portMAX_DELAY);
      serialHost.online       = true;
      serialHost.isSerial     = true;
      serialHost.hostId       = hId;
      serialHost.name         = name;
      serialHost.platform     = plat;
      serialHost.ip           = "usb-serial";
      serialHost.port         = (uint16_t)port;
      serialHost.routeSlug    = slug;
      serialHost.sourceMode   = src;
      serialHost.streamActive = strm;
      serialHost.buildId      = bId;
      serialHost.pinProtected = pinP;
      serialHost.lastSeenMs   = millis();

      if (bId != cachedBuildId) {
        cachedBuildId = bId;
        buildChanged = true;
      }
      String prevActive = activeHostId;
      if (activeHostId.length() == 0 || pref) {
        activeHostId = hId;
      }
      if (activeHostId != prevActive) buildChanged = true;
      xSemaphoreGive(stateMutex);

      if (buildChanged) clearStaticCache();
      pushStatusOverSerial();
      break;
    }

    case FT_HOST_BYE: {
      explicitHostStopped = true;
      lastHostHandshakeMs = 0;
      xSemaphoreTake(stateMutex, portMAX_DELAY);
      serialHost.online = false;
      if (activeHostId == serialHost.hostId) activeHostId = "";
      pruneExpiredHostsLocked();
      xSemaphoreGive(stateMutex);
      pushStatusOverSerial();
      break;
    }

    case FT_SET_WIFI: {
      // Wi-Fi SSID is permanently locked to open public AP "PRPWA_P"; only allow domain updates.
      String json((char*)payload, len);
      String newDom  = extractJsonString(json, "domain", "");
      if (newDom.length() > 0) applyDomain(newDom);
      pushStatusOverSerial();
      break;
    }

    case FT_SORT_COMMAND: {
      String json((char*)payload, len);
      handleSortCommandJson(json);
      break;
    }

    case FT_WASTE_CMD: {
      String json((char*)payload, len);
      handleWasteCmdJson(json);
      break;
    }

    case FT_SELECT_HOST: {
      String json((char*)payload, len);
      String hId = extractJsonString(json, "hostId", "");
      if (hId.length() > 0) {
        xSemaphoreTake(stateMutex, portMAX_DELAY);
        activeHostId = hId;
        xSemaphoreGive(stateMutex);
        clearStaticCache();
      }
      pushStatusOverSerial();
      break;
    }

    case FT_CAM_CTRL: {
      String json((char*)payload, len);
      applyCameraControlJson(json);
      break;
    }

    case FT_CAM_TOKENS: {
      String json((char*)payload, len);
      applyAllowedTokensJson(json);
      break;
    }

    case FT_HTTP_RES_START: {
      if (len < 12) break;
      uint32_t reqId   = (uint32_t)payload[0] | ((uint32_t)payload[1] << 8) | ((uint32_t)payload[2] << 16) | ((uint32_t)payload[3] << 24);
      uint16_t status  = (uint16_t)payload[4] | ((uint16_t)payload[5] << 8);
      uint32_t bodyLen = (uint32_t)payload[6] | ((uint32_t)payload[7] << 8) | ((uint32_t)payload[8] << 16) | ((uint32_t)payload[9] << 24);
      uint16_t metaLen = (uint16_t)payload[10] | ((uint16_t)payload[11] << 8);
      if (12 + metaLen > len) break;
      String metaJson((char*)(payload + 12), metaLen);

      SerialReqSlot* slot = findSerialSlot(reqId);
      if (slot) {
        xSemaphoreTake(slot->mutex, portMAX_DELAY);
        slot->statusCode      = status;
        slot->totalBodyLen    = bodyLen;
        slot->contentType     = extractJsonString(metaJson, "contentType", "application/octet-stream");
        slot->contentEncoding = extractJsonString(metaJson, "contentEncoding", "");
        slot->cacheControl    = extractJsonString(metaJson, "cacheControl", "");
        slot->etag            = extractJsonString(metaJson, "etag", "");
        slot->headerReady     = true;
        xSemaphoreGive(slot->mutex);
        xSemaphoreGive(slot->headerSem);
      }
      break;
    }

    case FT_HTTP_RES_CHUNK: {
      if (len <= 4) break;
      uint32_t reqId = (uint32_t)payload[0] | ((uint32_t)payload[1] << 8) | ((uint32_t)payload[2] << 16) | ((uint32_t)payload[3] << 24);
      uint16_t dataLen = (uint16_t)(len - 4);
      SerialReqSlot* slot = findSerialSlot(reqId);
      if (slot && !slot->aborted) {
        SerialChunk* chk = (SerialChunk*)malloc(sizeof(SerialChunk));
        uint8_t* dataBuf = (uint8_t*)allocBuf(dataLen);
        if (chk && dataBuf) {
          memcpy(dataBuf, payload + 4, dataLen);
          chk->len = dataLen;
          chk->data = dataBuf;
          chk->next = nullptr;
          xSemaphoreTake(slot->mutex, portMAX_DELAY);
          if (slot->tail) slot->tail->next = chk;
          else slot->head = chk;
          slot->tail = chk;
          slot->queuedBytes += dataLen;
          xSemaphoreGive(slot->mutex);
          xSemaphoreGive(slot->dataSem);
        } else {
          if (chk) free(chk);
          if (dataBuf) free(dataBuf);
        }
      }
      break;
    }

    case FT_HTTP_RES_END: {
      if (len < 4) break;
      uint32_t reqId = (uint32_t)payload[0] | ((uint32_t)payload[1] << 8) | ((uint32_t)payload[2] << 16) | ((uint32_t)payload[3] << 24);
      SerialReqSlot* slot = findSerialSlot(reqId);
      if (slot) {
        xSemaphoreTake(slot->mutex, portMAX_DELAY);
        slot->ended = true;
        xSemaphoreGive(slot->mutex);
        xSemaphoreGive(slot->dataSem);
      }
      break;
    }

    case FT_HTTP_RES_ABORT: {
      if (len < 4) break;
      uint32_t reqId = (uint32_t)payload[0] | ((uint32_t)payload[1] << 8) | ((uint32_t)payload[2] << 16) | ((uint32_t)payload[3] << 24);
      SerialReqSlot* slot = findSerialSlot(reqId);
      if (slot) {
        xSemaphoreTake(slot->mutex, portMAX_DELAY);
        slot->aborted = true;
        slot->ended = true;
        xSemaphoreGive(slot->mutex);
        xSemaphoreGive(slot->headerSem);
        xSemaphoreGive(slot->dataSem);
      }
      break;
    }
  }
}

void serialRxTask(void* param) {
  uint8_t* rxBuf = (uint8_t*)allocBuf(65536);
  int magicMatch = 0;

  while (true) {
    if (!Serial.available()) {
      vTaskDelay(1);
      continue;
    }

    while (magicMatch < 4) {
      if (!Serial.available()) {
        vTaskDelay(1);
        continue;
      }
      uint8_t b = (uint8_t)Serial.read();
      if (b == FRAME_MAGIC[magicMatch]) {
        magicMatch++;
      } else {
        magicMatch = (b == FRAME_MAGIC[0]) ? 1 : 0;
      }
    }
    magicMatch = 0;

    uint8_t hdr[5];
    if (!serialReadExact(hdr, 5, 500)) continue;
    uint8_t type = hdr[0];
    uint32_t plen = (uint32_t)hdr[1] | ((uint32_t)hdr[2] << 8) | ((uint32_t)hdr[3] << 16) | ((uint32_t)hdr[4] << 24);
    if (plen > 65536) continue;

    if (plen > 0) {
      if (!serialReadExact(rxBuf, plen, 1500)) continue;
    }

    uint8_t crcBytes[2];
    if (!serialReadExact(crcBytes, 2, 500)) continue;
    uint16_t rxCrc = (uint16_t)crcBytes[0] | ((uint16_t)crcBytes[1] << 8);

    uint16_t calcCrc = 0xFFFF;
    calcCrc = crc16Update(calcCrc, hdr, 5);
    if (plen > 0) calcCrc = crc16Update(calcCrc, rxBuf, plen);

    if (rxCrc == calcCrc) {
      handleIncomingFrame(type, rxBuf, plen);
    }
  }
}

// ============================================================================
// Camera Capture Task (Caches Latest Frame in PSRAM + Sends Preview over CSFP)
// ============================================================================
void cameraCaptureTask(void* param) {
  vTaskDelay(pdMS_TO_TICKS(180));
  initOnboardCamera();
  if (!cameraReady) {
    vTaskDelay(pdMS_TO_TICKS(600));
    initOnboardCamera();
  }
  pushStatusOverSerial();

  uint8_t* scaledRgbBuf = (uint8_t*)allocBuf(400 * 300 * 2);
  uint32_t lastSerialPushMs = 0;
  uint32_t seq = 0;

  while (true) {
    HostEntry active;
    bool hostOnline = getActiveHost(active);
    bool wifiClientsWaiting = (WiFi.softAPgetStationNum() > 0);
    bool shouldCapture = cameraReady && camCaptureEnabled &&
                         ((hostOnline && active.streamActive && active.sourceMode == "esp32") ||
                          (!hostOnline && wifiClientsWaiting));

    if (!shouldCapture) {
      if (cameraReady) {
        camera_fb_t* drain = esp_camera_fb_get();
        if (drain) esp_camera_fb_return(drain);
      }
      vTaskDelay(pdMS_TO_TICKS(50));
      continue;
    }

    camera_fb_t* fb = esp_camera_fb_get();
    if (!fb) {
      vTaskDelay(pdMS_TO_TICKS(30));
      continue;
    }

    uint8_t* jpgPtr = nullptr;
    size_t jpgLen = 0;
    uint8_t* allocatedJpg = nullptr;
    uint16_t outW = (uint16_t)fb->width;
    uint16_t outH = (uint16_t)fb->height;

    if (fb->format == PIXFORMAT_JPEG) {
      jpgPtr = fb->buf;
      jpgLen = fb->len;
    } else {
      uint8_t qPct = (uint8_t)map(constrain(camQuality, 6, 45), 6, 45, 85, 35);
      if (camResolution == "WIDE" &&
          fb->format == PIXFORMAT_RGB565 &&
          scaledRgbBuf != nullptr &&
          fb->width == 800 && fb->height == 600) {
        const uint16_t dstW = 400;
        const uint16_t dstH = 300;
        const uint16_t* src = (const uint16_t*)fb->buf;
        uint16_t* dst = (uint16_t*)scaledRgbBuf;
        // 2x2 big-endian RGB565 box filter preserves tiny/corner details instead of dropping 75% pixels
        for (uint16_t y = 0; y < dstH; y++) {
          const uint16_t* row0 = src + ((size_t)y * 2) * 800;
          const uint16_t* row1 = row0 + 800;
          uint16_t* outRow = dst + (size_t)y * dstW;
          for (uint16_t x = 0; x < dstW; x++) {
            size_t sx = (size_t)x * 2;
            uint16_t p00 = __builtin_bswap16(row0[sx]);
            uint16_t p10 = __builtin_bswap16(row0[sx + 1]);
            uint16_t p01 = __builtin_bswap16(row1[sx]);
            uint16_t p11 = __builtin_bswap16(row1[sx + 1]);
            uint16_t r = (((p00 >> 11) + (p10 >> 11) + (p01 >> 11) + (p11 >> 11) + 2) >> 2) & 0x1F;
            uint16_t g = ((((p00 >> 5) & 0x3F) + ((p10 >> 5) & 0x3F) + ((p01 >> 5) & 0x3F) + ((p11 >> 5) & 0x3F) + 2) >> 2) & 0x3F;
            uint16_t b = (((p00 & 0x1F) + (p10 & 0x1F) + (p01 & 0x1F) + (p11 & 0x1F) + 2) >> 2) & 0x1F;
            outRow[x] = __builtin_bswap16((uint16_t)((r << 11) | (g << 5) | b));
          }
        }
        camera_fb_t scaledFb = *fb;
        scaledFb.buf = scaledRgbBuf;
        scaledFb.width = dstW;
        scaledFb.height = dstH;
        scaledFb.len = (size_t)dstW * dstH * 2;
        if (frame2jpg(&scaledFb, qPct, &allocatedJpg, &jpgLen)) {
          jpgPtr = allocatedJpg;
          outW = dstW;
          outH = dstH;
        }
      } else if (frame2jpg(fb, qPct, &allocatedJpg, &jpgLen)) {
        jpgPtr = allocatedJpg;
      }
    }

    if (jpgPtr != nullptr && jpgLen >= 128 && jpgLen <= MAX_CAM_FRAME_SZ) {
      seq++;
      xSemaphoreTake(camBufMutex, portMAX_DELAY);
      if (latestCamBuf != nullptr) {
        memcpy(latestCamBuf, jpgPtr, jpgLen);
        latestCamLen = jpgLen;
        latestCamW   = outW;
        latestCamH   = outH;
        latestCamSeq = seq;
      }
      xSemaphoreGive(camBufMutex);

      // Push preview frame to Windows Host over USB CSFP without starving HTTP proxy responses
      uint32_t now = millis();
      uint32_t intervalMs = (activeSerialHttpCount > 0) ? 180 : 95;
      if (serialHost.online && (now - lastSerialPushMs >= intervalMs)) {
        lastSerialPushMs = now;
        uint8_t meta[8];
        meta[0] = (uint8_t)(seq & 0xFF);
        meta[1] = (uint8_t)((seq >> 8) & 0xFF);
        meta[2] = (uint8_t)((seq >> 16) & 0xFF);
        meta[3] = (uint8_t)((seq >> 24) & 0xFF);
        meta[4] = (uint8_t)(outW & 0xFF);
        meta[5] = (uint8_t)((outW >> 8) & 0xFF);
        meta[6] = (uint8_t)(outH & 0xFF);
        meta[7] = (uint8_t)((outH >> 8) & 0xFF);
        sendFrameTwoParts(FT_CAM_FRAME, meta, 8, jpgPtr, jpgLen);
      }
    }

    if (allocatedJpg != nullptr) {
      free(allocatedJpg);
    }
    esp_camera_fb_return(fb);
    vTaskDelay(pdMS_TO_TICKS(15));
  }
}

// ============================================================================
// Gateway HTML UI (Standby & Host Picker)
// ============================================================================
String buildGatewayHtml() {
  String statusJson = buildStatusJson(false);
  String html;
  html.reserve(3200);
  html += F(R"HTML(<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>PRPWA_P • Smart Waste AI Dashboard</title>
<style>
  *{box-sizing:border-box;margin:0;padding:0}
  body{background:#020305;color:#f4f4f5;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;min-height:100vh;padding:18px}
  .wrap{max-width:720px;margin:0 auto;display:grid;gap:14px}
  .card{background:#0a0d14;border:1px solid #1e293b;border-radius:16px;padding:18px}
  .badge{display:inline-flex;align-items:center;gap:8px;padding:4px 10px;border-radius:999px;background:rgba(16,185,129,.12);border:1px solid rgba(16,185,129,.3);color:#34d399;font-size:11px;font-weight:700;letter-spacing:.1em;text-transform:uppercase;margin-bottom:10px}
  h1{font-size:20px;font-weight:800;margin-bottom:4px}
  p.sub{font-size:12.5px;color:#94a3b8;line-height:1.45}
  .grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(140px,1fr));gap:10px;margin-top:12px}
  .tile{background:#04060a;border:1px solid #1e293b;border-radius:12px;padding:10px}
  .tile span{display:block;font-size:10px;color:#64748b;text-transform:uppercase;letter-spacing:.08em}
  .tile b{font-size:15px;color:#e2e8f0;margin-top:3px;display:block}
  img{width:100%;max-height:320px;object-fit:contain;background:#000;border-radius:12px;border:1px solid #1e293b}
  .btn{display:inline-flex;align-items:center;justify-content:center;padding:10px 14px;border-radius:10px;border:none;background:#10b981;color:#03140e;font-weight:800;font-size:12px;cursor:pointer;text-decoration:none}
</style>
</head>
<body>
<div class="wrap">
  <div class="card">
    <div class="badge">PRPWA_P • Open Public Wi-Fi</div>
    <h1>Smart Waste Segregation Live Monitor</h1>
    <p class="sub" id="hostMsg">ESP32-S3 Standalone Mode (connect USB to Windows AI Server for full RL training &amp; dashboard).</p>
    <div class="grid">
      <div class="tile"><span>IR Sensor</span><b id="irVal">-</b></div>
      <div class="tile"><span>Metal Prox</span><b id="proxVal">-</b></div>
      <div class="tile"><span>Rain AO / Base</span><b id="rainVal">-</b></div>
      <div class="tile"><span>State / Bin</span><b id="stateVal">-</b></div>
    </div>
    <div style="margin-top:12px;display:flex;gap:8px;flex-wrap:wrap">
      <button class="btn" onclick="fetch('/esp-api/waste-cmd',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({cmd:'sort_now'})})">Sort Now</button>
      <a id="openBtn" href="/" class="btn" style="display:none;background:#38bdf8;color:#020617">Open Full AI Dashboard</a>
    </div>
  </div>
  <div class="card">
    <img id="cam" src="/esp-api/cam.jpg" alt="ESP32-S3 Camera" />
  </div>
</div>
<script>
const initial = )HTML");
  html += statusJson;
  html += F(R"HTML(;
function render(d){
  const w = d.waste || {};
  document.getElementById('irVal').textContent = w.ir ? 'OBJECT DETECTED' : 'Clear';
  document.getElementById('proxVal').textContent = w.prox ? 'METAL DETECTED' : 'None';
  document.getElementById('rainVal').textContent = (w.rainAo ?? '-') + ' / ' + (w.rainBase ?? '-') + (w.rainWet ? ' (WET)' : '');
  document.getElementById('stateVal').textContent = (w.state || 'IDLE') + ' • ' + (w.activeBin || 'DRY');
  const openBtn = document.getElementById('openBtn');
  if(d.hosts && d.hosts.length > 0){
    const active = d.hosts.find(h => h.active) || d.hosts[0];
    const slug = (active && active.routeSlug) ? active.routeSlug : 'dashboard';
    openBtn.href = '/' + slug;
    openBtn.style.display = 'inline-flex';
    document.getElementById('hostMsg').textContent = 'Windows AI/RL Host connected over USB — redirecting to full live dashboard...';
  }
}
render(initial);
setInterval(()=>{
  const img = document.getElementById('cam');
  if(img) img.src = '/esp-api/cam.jpg?_=' + Date.now();
}, 450);
setInterval(async ()=>{
  try{
    const r = await fetch('/esp-api/info?_=' + Date.now());
    const d = await r.json();
    render(d);
    if(d.hosts && d.hosts.length > 0){
      const active = d.hosts.find(h => h.active) || d.hosts[0];
      location.href = '/' + (active.routeSlug || 'dashboard');
    }
  }catch(e){}
}, 1800);
</script>
</body>
</html>)HTML");
  return html;
}

// ============================================================================
// HTTP Helpers & Reverse Proxy Handlers
// ============================================================================
const char* httpReasonPhrase(uint16_t code) {
  switch (code) {
    case 200: return "OK";
    case 201: return "Created";
    case 204: return "No Content";
    case 302: return "Found";
    case 304: return "Not Modified";
    case 400: return "Bad Request";
    case 401: return "Unauthorized";
    case 403: return "Forbidden";
    case 404: return "Not Found";
    case 500: return "Internal Server Error";
    case 502: return "Bad Gateway";
    case 503: return "Service Unavailable";
    case 504: return "Gateway Timeout";
    default:  return "OK";
  }
}

bool writeAllToClient(WiFiClient& client, const uint8_t* data, size_t len) {
  size_t sent = 0;
  uint32_t stallStart = millis();
  while (sent < len && client.connected()) {
    size_t chunk = min((size_t)4096, len - sent);
    size_t w = client.write(data + sent, chunk);
    if (w == 0) {
      if (millis() - stallStart > 3000) return false;
      vTaskDelay(1);
    } else {
      sent += w;
      stallStart = millis();
    }
  }
  return sent == len;
}

void sendHttpSimple(WiFiClient& client, int code, const char* statusText, const char* contentType, const String& body, bool closeConn = true) {
  String hdr = "HTTP/1.1 " + String(code) + " " + String(statusText) + "\r\n";
  hdr += "Content-Type: " + String(contentType) + "\r\n";
  hdr += "Content-Length: " + String(body.length()) + "\r\n";
  hdr += "Cache-Control: no-store\r\n";
  hdr += "Access-Control-Allow-Origin: *\r\n";
  hdr += "Access-Control-Allow-Headers: Content-Type, Authorization\r\n";
  hdr += "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n";
  hdr += String("Connection: ") + (closeConn ? "close" : "keep-alive") + "\r\n\r\n";
  writeAllToClient(client, (const uint8_t*)hdr.c_str(), hdr.length());
  if (body.length() > 0) writeAllToClient(client, (const uint8_t*)body.c_str(), body.length());
}

void sendHttpRedirect(WiFiClient& client, const String& location) {
  String hdr = "HTTP/1.1 302 Found\r\nLocation: " + location + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
  client.print(hdr);
}

bool readHttpLine(WiFiClient& client, String& out, uint32_t timeoutMs) {
  out = "";
  uint32_t start = millis();
  while (true) {
    if (client.available()) {
      int c = client.read();
      if (c < 0) continue;
      if (c == '\n') return true;
      if (c != '\r' && out.length() < 1024) out += (char)c;
      start = millis();
    } else {
      if (!client.connected() || millis() - start > timeoutMs) return out.length() > 0;
      vTaskDelay(1);
    }
  }
}

bool readHttpRequest(WiFiClient& client, ParsedHttpReq& req, uint32_t firstByteTimeoutMs, int& errStatus) {
  errStatus = 0;
  req.body = nullptr;
  req.bodyLen = 0;
  req.contentLength = 0;
  req.rawHeadersForward = "";

  uint32_t start = millis();
  while (client.connected() && !client.available()) {
    if (millis() - start > firstByteTimeoutMs) return false;
    vTaskDelay(1);
  }
  if (!client.available()) return false;

  String reqLine;
  if (!readHttpLine(client, reqLine, 3000)) return false;
  reqLine.trim();
  if (reqLine.length() == 0) return false;

  int sp1 = reqLine.indexOf(' ');
  int sp2 = reqLine.indexOf(' ', sp1 + 1);
  if (sp1 <= 0 || sp2 <= sp1) {
    errStatus = 400;
    return false;
  }
  req.method = reqLine.substring(0, sp1);
  req.path   = reqLine.substring(sp1 + 1, sp2);
  if (req.path.length() == 0) req.path = "/";

  while (client.connected() || client.available()) {
    String line;
    if (!readHttpLine(client, line, 3000)) break;
    line.trim();
    if (line.length() == 0) break;

    int col = line.indexOf(':');
    if (col <= 0) continue;
    String k = line.substring(0, col);
    String v = line.substring(col + 1);
    k.trim();
    v.trim();
    String kl = k;
    kl.toLowerCase();

    if (kl == "host") req.host = v;
    else if (kl == "authorization") req.authorization = v;
    else if (kl == "content-type") req.contentType = v;
    else if (kl == "accept-encoding") req.acceptEncoding = v;
    else if (kl == "connection") req.connection = v;
    else if (kl == "content-length") req.contentLength = v.toInt();

    if (kl != "connection" && kl != "host" && kl != "content-length") {
      req.rawHeadersForward += k + ": " + v + "\r\n";
    }
  }

  if (req.contentLength > 0) {
    if ((size_t)req.contentLength > MAX_REQ_BODY_SZ) {
      errStatus = 413;
      return false;
    }
    req.body = (uint8_t*)allocBuf(req.contentLength + 1);
    if (!req.body) {
      errStatus = 500;
      return false;
    }
    size_t got = 0;
    uint32_t bStart = millis();
    while (got < (size_t)req.contentLength) {
      if (client.available()) {
        int r = client.read(req.body + got, req.contentLength - got);
        if (r > 0) {
          got += (size_t)r;
          bStart = millis();
        }
      } else {
        if (!client.connected() || millis() - bStart > 5000) {
          free(req.body);
          req.body = nullptr;
          errStatus = 408;
          return false;
        }
        vTaskDelay(1);
      }
    }
    req.body[req.contentLength] = 0;
    req.bodyLen = req.contentLength;
  }
  return true;
}

bool tryServeFromCache(WiFiClient& client, const ParsedHttpReq& req) {
  if (req.method != "GET") return false;
  String cleanPath = req.path;
  int q = cleanPath.indexOf('?');
  if (q >= 0) cleanPath = cleanPath.substring(0, q);
  if (!isCacheableStaticPath(cleanPath)) return false;

  bool wantsGzip = req.acceptEncoding.indexOf("gzip") >= 0;
  String keyGz  = cleanPath + ":gz";
  String keyRaw = cleanPath + ":raw";

  xSemaphoreTake(cacheMutex, portMAX_DELAY);
  int matchIdx = -1;
  for (int i = 0; i < MAX_CACHE_ENTRIES; i++) {
    if (!staticCache[i].used) continue;
    if (wantsGzip && staticCache[i].key == keyGz) { matchIdx = i; break; }
    if (staticCache[i].key == keyRaw) { matchIdx = i; break; }
  }
  if (matchIdx >= 0) {
    CacheEntry& e = staticCache[matchIdx];
    e.lastUsedMs = millis();
    String hdr = "HTTP/1.1 200 OK\r\n";
    hdr += "Content-Type: " + e.contentType + "\r\n";
    hdr += "Content-Length: " + String(e.size) + "\r\n";
    if (e.isGzip) hdr += "Content-Encoding: gzip\r\n";
    if (e.cacheControl.length() > 0) hdr += "Cache-Control: " + e.cacheControl + "\r\n";
    if (e.etag.length() > 0) hdr += "ETag: " + e.etag + "\r\n";
    hdr += "Connection: close\r\n\r\n";
    client.print(hdr);
    writeAllToClient(client, e.data, e.size);
    xSemaphoreGive(cacheMutex);
    return true;
  }
  xSemaphoreGive(cacheMutex);
  return false;
}

void storeInCache(const String& reqPath, const String& ct, bool isGzip, const String& cc, const String& etag, const uint8_t* data, size_t size) {
  if (!psramFound() || size == 0 || size > MAX_CACHE_ITEM_SZ) return;
  String cleanPath = reqPath;
  int q = cleanPath.indexOf('?');
  if (q >= 0) cleanPath = cleanPath.substring(0, q);
  if (!isCacheableStaticPath(cleanPath)) return;

  String key = cleanPath + (isGzip ? ":gz" : ":raw");
  uint8_t* copy = (uint8_t*)ps_malloc(size);
  if (!copy) return;
  memcpy(copy, data, size);

  xSemaphoreTake(cacheMutex, portMAX_DELAY);
  int freeIdx = -1;
  int oldestIdx = 0;
  uint32_t oldestTs = UINT32_MAX;
  for (int i = 0; i < MAX_CACHE_ENTRIES; i++) {
    if (staticCache[i].used && staticCache[i].key == key) {
      free(staticCache[i].data);
      staticCache[i].used = false;
      freeIdx = i;
      break;
    }
    if (!staticCache[i].used && freeIdx < 0) freeIdx = i;
    if (staticCache[i].used && staticCache[i].lastUsedMs < oldestTs) {
      oldestTs = staticCache[i].lastUsedMs;
      oldestIdx = i;
    }
  }
  if (freeIdx < 0) {
    freeIdx = oldestIdx;
    if (staticCache[freeIdx].data) free(staticCache[freeIdx].data);
  }
  staticCache[freeIdx].used         = true;
  staticCache[freeIdx].key          = key;
  staticCache[freeIdx].contentType  = ct;
  staticCache[freeIdx].cacheControl = cc;
  staticCache[freeIdx].etag         = etag;
  staticCache[freeIdx].isGzip       = isGzip;
  staticCache[freeIdx].data         = copy;
  staticCache[freeIdx].size         = size;
  staticCache[freeIdx].lastUsedMs   = millis();
  xSemaphoreGive(cacheMutex);
}

bool tryServeOnboardCamDirect(WiFiClient& client, const ParsedHttpReq& req, const HostEntry& active) {
  String cleanPath = req.path;
  int q = cleanPath.indexOf('?');
  if (q >= 0) cleanPath = cleanPath.substring(0, q);

  bool isSingleFrame = (cleanPath == "/api/frame.jpg" || cleanPath.endsWith("/api/frame.jpg"));
  bool isMjpegStream = (cleanPath == "/api/stream" || cleanPath.endsWith("/api/stream"));
  if (!isSingleFrame && !isMjpegStream) return false;

  if (active.sourceMode != "esp32") return false;

  if (!active.streamActive) {
    sendHttpSimple(client, 503, "Service Unavailable", "application/json", "{\"error\":\"Stream paused by Windows Host\"}");
    return true;
  }

  if (!isViewerAuthorized(req)) {
    sendHttpSimple(client, 401, "Unauthorized", "application/json", "{\"error\":\"Viewer PIN required\"}");
    return true;
  }

  if (!cameraReady) {
    sendHttpSimple(client, 503, "Service Unavailable", "application/json",
      String("{\"error\":\"ESP32-S3 camera not ready: ") + jsonEscape(cameraError) + "\"}");
    return true;
  }

  if (isSingleFrame) {
    uint8_t* copy = nullptr;
    size_t copyLen = 0;
    xSemaphoreTake(camBufMutex, portMAX_DELAY);
    if (latestCamBuf != nullptr && latestCamLen > 0) {
      copy = (uint8_t*)allocBuf(latestCamLen);
      if (copy) {
        memcpy(copy, latestCamBuf, latestCamLen);
        copyLen = latestCamLen;
      }
    }
    xSemaphoreGive(camBufMutex);

    if (!copy || copyLen == 0) {
      if (copy) free(copy);
      sendHttpSimple(client, 503, "Service Unavailable", "application/json", "{\"error\":\"Waiting for camera frame\"}");
      return true;
    }

    String hdr = "HTTP/1.1 200 OK\r\n";
    hdr += "Content-Type: image/jpeg\r\n";
    hdr += "Content-Length: " + String(copyLen) + "\r\n";
    hdr += "Cache-Control: no-store, no-cache\r\n";
    hdr += "Access-Control-Allow-Origin: *\r\n";
    hdr += "Connection: close\r\n\r\n";
    writeAllToClient(client, (const uint8_t*)hdr.c_str(), hdr.length());
    writeAllToClient(client, copy, copyLen);
    free(copy);
    return true;
  }

  // Direct MJPEG stream from PSRAM cache
  String startHdr = "HTTP/1.1 200 OK\r\n"
                    "Content-Type: multipart/x-mixed-replace; boundary=livecamframe\r\n"
                    "Cache-Control: no-store\r\n"
                    "Access-Control-Allow-Origin: *\r\n"
                    "Connection: close\r\n\r\n";
  if (!writeAllToClient(client, (const uint8_t*)startHdr.c_str(), startHdr.length())) {
    return true;
  }

  uint32_t lastSeq = 0;
  uint8_t* copy = (uint8_t*)allocBuf(MAX_CAM_FRAME_SZ);
  if (!copy) return true;

  while (client.connected()) {
    HostEntry cur;
    if (!getActiveHost(cur) || !cur.streamActive || cur.sourceMode != "esp32") break;

    size_t copyLen = 0;
    uint32_t curSeq = 0;
    xSemaphoreTake(camBufMutex, portMAX_DELAY);
    if (latestCamBuf != nullptr && latestCamLen > 0 && latestCamSeq != lastSeq) {
      copyLen = latestCamLen;
      curSeq = latestCamSeq;
      memcpy(copy, latestCamBuf, copyLen);
    }
    xSemaphoreGive(camBufMutex);

    if (copyLen > 0) {
      lastSeq = curSeq;
      String partHdr = "--livecamframe\r\nContent-Type: image/jpeg\r\nContent-Length: " + String(copyLen) + "\r\n\r\n";
      if (!writeAllToClient(client, (const uint8_t*)partHdr.c_str(), partHdr.length())) break;
      if (!writeAllToClient(client, copy, copyLen)) break;
      if (!writeAllToClient(client, (const uint8_t*)"\r\n", 2)) break;
    } else {
      vTaskDelay(pdMS_TO_TICKS(15));
    }
  }

  free(copy);
  return true;
}

void proxyViaSerial(WiFiClient& client, const ParsedHttpReq& req) {
  if (tryServeFromCache(client, req)) return;

  xSemaphoreTake(stateMutex, portMAX_DELAY);
  uint32_t reqId = nextReqId++;
  xSemaphoreGive(stateMutex);

  SerialReqSlot* slot = allocSerialSlot(reqId);
  if (!slot) {
    sendHttpSimple(client, 503, "Service Unavailable", "application/json", "{\"error\":\"Gateway serial bridge busy\"}");
    return;
  }

  activeSerialHttpCount++;

  String meta = "{";
  meta += "\"method\":\"" + jsonEscape(req.method) + "\",";
  meta += "\"path\":\"" + jsonEscape(req.path) + "\",";
  meta += "\"remoteIp\":\"" + jsonEscape(client.remoteIP().toString()) + "\",";
  meta += "\"headers\":{";
  bool needComma = false;
  if (req.authorization.length() > 0) {
    meta += "\"authorization\":\"" + jsonEscape(req.authorization) + "\"";
    needComma = true;
  }
  if (req.contentType.length() > 0) {
    if (needComma) meta += ",";
    meta += "\"content-type\":\"" + jsonEscape(req.contentType) + "\"";
    needComma = true;
  }
  if (req.acceptEncoding.length() > 0) {
    if (needComma) meta += ",";
    meta += "\"accept-encoding\":\"" + jsonEscape(req.acceptEncoding) + "\"";
  }
  meta += "}}";

  uint16_t metaLen = (uint16_t)meta.length();
  uint32_t totalLen = 6 + metaLen + req.bodyLen;
  uint8_t* pkt = (uint8_t*)allocBuf(totalLen);
  if (!pkt) {
    activeSerialHttpCount--;
    releaseSerialSlot(slot);
    sendHttpSimple(client, 500, "Internal Error", "text/plain", "Out of memory");
    return;
  }
  pkt[0] = (uint8_t)(reqId & 0xFF);
  pkt[1] = (uint8_t)((reqId >> 8) & 0xFF);
  pkt[2] = (uint8_t)((reqId >> 16) & 0xFF);
  pkt[3] = (uint8_t)((reqId >> 24) & 0xFF);
  pkt[4] = (uint8_t)(metaLen & 0xFF);
  pkt[5] = (uint8_t)((metaLen >> 8) & 0xFF);
  memcpy(pkt + 6, meta.c_str(), metaLen);
  if (req.bodyLen > 0 && req.body) memcpy(pkt + 6 + metaLen, req.body, req.bodyLen);

  sendFrame(FT_HTTP_REQ, pkt, totalLen);
  free(pkt);

  if (xSemaphoreTake(slot->headerSem, pdMS_TO_TICKS(SERIAL_RESP_TMO_MS)) != pdTRUE || slot->aborted) {
    activeSerialHttpCount--;
    releaseSerialSlot(slot);
    sendHttpSimple(client, 504, "Gateway Timeout", "application/json", "{\"error\":\"Windows host did not respond over USB serial\"}");
    return;
  }

  xSemaphoreTake(slot->mutex, portMAX_DELAY);
  uint16_t statusCode   = slot->statusCode;
  uint32_t totalBodyLen = slot->totalBodyLen;
  String ct             = slot->contentType;
  String ce             = slot->contentEncoding;
  String cc             = slot->cacheControl;
  String etag           = slot->etag;
  xSemaphoreGive(slot->mutex);

  String cleanPath = req.path;
  int q = cleanPath.indexOf('?');
  if (q >= 0) cleanPath = cleanPath.substring(0, q);

  bool shouldCache = (req.method == "GET" && statusCode == 200 && totalBodyLen > 0 &&
                      totalBodyLen <= MAX_CACHE_ITEM_SZ && isCacheableStaticPath(cleanPath) && psramFound());
  uint8_t* cacheAccum = shouldCache ? (uint8_t*)ps_malloc(totalBodyLen) : nullptr;
  size_t cachePos = 0;

  String hdr = "HTTP/1.1 " + String(statusCode) + " " + String(httpReasonPhrase(statusCode)) + "\r\n";
  hdr += "Content-Type: " + ct + "\r\n";
  if (ce.length() > 0) hdr += "Content-Encoding: " + ce + "\r\n";
  if (cc.length() > 0) hdr += "Cache-Control: " + cc + "\r\n";
  if (etag.length() > 0) hdr += "ETag: " + etag + "\r\n";
  if (totalBodyLen != 0xFFFFFFFF) hdr += "Content-Length: " + String(totalBodyLen) + "\r\n";
  hdr += "Access-Control-Allow-Origin: *\r\n";
  hdr += "Connection: close\r\n\r\n";
  bool ok = writeAllToClient(client, (const uint8_t*)hdr.c_str(), hdr.length());
  if (!ok) {
    uint8_t ab[4] = { (uint8_t)(reqId & 0xFF), (uint8_t)((reqId >> 8) & 0xFF), (uint8_t)((reqId >> 16) & 0xFF), (uint8_t)((reqId >> 24) & 0xFF) };
    sendFrame(FT_HTTP_RES_ABORT, ab, 4);
  }
  while (ok) {
    xSemaphoreTake(slot->mutex, portMAX_DELAY);
    SerialChunk* chk = slot->head;
    if (chk) {
      slot->head = chk->next;
      if (!slot->head) slot->tail = nullptr;
      slot->queuedBytes -= chk->len;
    }
    bool done = (chk == nullptr && (slot->ended || slot->aborted));
    xSemaphoreGive(slot->mutex);

    if (chk) {
      if (client.connected()) ok = writeAllToClient(client, chk->data, chk->len);
      else ok = false;

      if (cacheAccum && cachePos + chk->len <= totalBodyLen) {
        memcpy(cacheAccum + cachePos, chk->data, chk->len);
        cachePos += chk->len;
      }
      free(chk->data);
      free(chk);
      if (!ok) {
        uint8_t ab[4] = { (uint8_t)(reqId & 0xFF), (uint8_t)((reqId >> 8) & 0xFF), (uint8_t)((reqId >> 16) & 0xFF), (uint8_t)((reqId >> 24) & 0xFF) };
        sendFrame(FT_HTTP_RES_ABORT, ab, 4);
        break;
      }
      continue;
    }

    if (done) break;
    if (xSemaphoreTake(slot->dataSem, pdMS_TO_TICKS(SERIAL_RESP_TMO_MS)) != pdTRUE) {
      ok = false;
      break;
    }
  }

  if (ok && cacheAccum && cachePos == totalBodyLen) {
    storeInCache(req.path, ct, (ce == "gzip"), cc, etag, cacheAccum, cachePos);
  }
  if (cacheAccum) free(cacheAccum);
  activeSerialHttpCount--;
  releaseSerialSlot(slot);
}

void proxyViaWifiHost(WiFiClient& client, const ParsedHttpReq& req, const HostEntry& host) {
  WiFiClient upstream;
  upstream.setTimeout(5000);
  if (!upstream.connect(host.ip.c_str(), host.port, 3000)) {
    sendHttpSimple(client, 502, "Bad Gateway", "application/json", "{\"error\":\"Windows Host unreachable on Wi-Fi\"}");
    return;
  }

  String out = req.method + " " + req.path + " HTTP/1.1\r\n";
  out += "Host: " + host.ip + ":" + String(host.port) + "\r\n";
  out += "X-Forwarded-For: " + client.remoteIP().toString() + "\r\n";
  out += req.rawHeadersForward;
  if (req.bodyLen > 0) out += "Content-Length: " + String(req.bodyLen) + "\r\n";
  out += "Connection: close\r\n\r\n";
  upstream.print(out);
  if (req.bodyLen > 0 && req.body) {
    upstream.write(req.body, req.bodyLen);
  }

  uint8_t* buf = (uint8_t*)allocBuf(4096);
  if (!buf) {
    upstream.stop();
    sendHttpSimple(client, 500, "Internal Error", "text/plain", "Out of memory");
    return;
  }
  uint32_t lastActivity = millis();
  while (upstream.connected() || upstream.available()) {
    int avail = upstream.available();
    if (avail > 0) {
      int n = upstream.read(buf, min(4096, avail));
      if (n > 0 && client.connected()) {
        if (!writeAllToClient(client, buf, (size_t)n)) break;
        lastActivity = millis();
      }
    } else {
      if (millis() - lastActivity > 8000) break;
      vTaskDelay(1);
    }
  }
  free(buf);
  upstream.stop();
}

void handleGatewayLocalEndpoint(WiFiClient& client, const ParsedHttpReq& req) {
  String cleanPath = req.path;
  int q = cleanPath.indexOf('?');
  if (q >= 0) cleanPath = cleanPath.substring(0, q);

  if (req.method == "OPTIONS") {
    sendHttpSimple(client, 204, "No Content", "text/plain", "");
    return;
  }

  if (cleanPath == "/esp-api/info") {
    sendHttpSimple(client, 200, "OK", "application/json", buildStatusJson(false));
    return;
  }

  if (cleanPath == "/esp-api/waste-cmd" && req.method == "POST") {
    String bodyStr = req.body ? String((char*)req.body) : "{}";
    handleWasteCmdJson(bodyStr);
    sendHttpSimple(client, 200, "OK", "application/json", "{\"ok\":true}");
    return;
  }

  if (cleanPath == "/esp-api/cam.jpg") {
    uint8_t* copy = nullptr;
    size_t copyLen = 0;
    xSemaphoreTake(camBufMutex, portMAX_DELAY);
    if (latestCamBuf != nullptr && latestCamLen > 0) {
      copy = (uint8_t*)allocBuf(latestCamLen);
      if (copy) {
        memcpy(copy, latestCamBuf, latestCamLen);
        copyLen = latestCamLen;
      }
    }
    xSemaphoreGive(camBufMutex);
    if (!copy || copyLen == 0) {
      if (copy) free(copy);
      sendHttpSimple(client, 503, "Service Unavailable", "text/plain", "No frame");
      return;
    }
    String hdr = "HTTP/1.1 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: " + String(copyLen) + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
    writeAllToClient(client, (const uint8_t*)hdr.c_str(), hdr.length());
    writeAllToClient(client, copy, copyLen);
    free(copy);
    return;
  }

  if (cleanPath == "/esp-api/register" && req.method == "POST") {
    String bodyStr = req.body ? String((char*)req.body) : "{}";
    String hId  = extractJsonString(bodyStr, "hostId", "windows-wifi");
    String name = extractJsonString(bodyStr, "name", "Windows Host");
    String plat = extractJsonString(bodyStr, "platform", "windows");
    String slug = extractJsonString(bodyStr, "routeSlug", "live");
    String src  = extractJsonString(bodyStr, "sourceMode", "esp32");
    String dom  = extractJsonString(bodyStr, "domain", "");
    String bId  = extractJsonString(bodyStr, "buildId", "v1");
    int    port = extractJsonInt(bodyStr, "port", 1988);
    bool   pinP = extractJsonBool(bodyStr, "pinProtected", false);
    bool   strm = extractJsonBool(bodyStr, "streamActive", true);
    bool   pref = extractJsonBool(bodyStr, "preferActive", true);
    String remoteIp = client.remoteIP().toString();

    if (dom.length() > 0) applyDomain(dom);

    explicitHostStopped = false;
    lastHostHandshakeMs = millis();

    bool buildChanged = false;
    xSemaphoreTake(stateMutex, portMAX_DELAY);
    int slot = -1;
    int freeSlot = -1;
    for (int i = 0; i < MAX_WIFI_HOSTS; i++) {
      if (wifiHosts[i].online && wifiHosts[i].hostId == hId) { slot = i; break; }
      if (!wifiHosts[i].online && freeSlot < 0) freeSlot = i;
    }
    if (slot < 0) slot = (freeSlot >= 0) ? freeSlot : 0;

    wifiHosts[slot].online       = true;
    wifiHosts[slot].isSerial     = false;
    wifiHosts[slot].hostId       = hId;
    wifiHosts[slot].name         = name;
    wifiHosts[slot].platform     = plat;
    wifiHosts[slot].ip           = remoteIp;
    wifiHosts[slot].port         = (uint16_t)port;
    wifiHosts[slot].routeSlug    = slug;
    wifiHosts[slot].sourceMode   = src;
    wifiHosts[slot].streamActive = strm;
    wifiHosts[slot].buildId      = bId;
    wifiHosts[slot].pinProtected = pinP;
    wifiHosts[slot].lastSeenMs   = millis();

    if (bId != cachedBuildId) {
      cachedBuildId = bId;
      buildChanged = true;
    }
    String prevActive = activeHostId;
    if (activeHostId.length() == 0 || pref) {
      activeHostId = hId;
    }
    if (activeHostId != prevActive) buildChanged = true;
    xSemaphoreGive(stateMutex);

    if (buildChanged) clearStaticCache();
    pushStatusOverSerial();
    sendHttpSimple(client, 200, "OK", "application/json", buildStatusJson(false));
    return;
  }

  if (cleanPath == "/esp-api/unregister" && req.method == "POST") {
    String bodyStr = req.body ? String((char*)req.body) : "{}";
    String hId = extractJsonString(bodyStr, "hostId", "");
    xSemaphoreTake(stateMutex, portMAX_DELAY);
    for (int i = 0; i < MAX_WIFI_HOSTS; i++) {
      if (wifiHosts[i].online && wifiHosts[i].hostId == hId) {
        wifiHosts[i].online = false;
      }
    }
    if (activeHostId == hId) activeHostId = "";
    pruneExpiredHostsLocked();
    xSemaphoreGive(stateMutex);
    pushStatusOverSerial();
    sendHttpSimple(client, 200, "OK", "application/json", "{\"ok\":true}");
    return;
  }

  if (cleanPath == "/esp-api/wifi-config" && req.method == "POST") {
    sendHttpSimple(client, 403, "Forbidden", "application/json", "{\"error\":\"PRPWA_P open AP is managed automatically\"}");
    return;
  }

  if (cleanPath == "/_gateway" || cleanPath == "/_portal") {
    sendHttpSimple(client, 200, "OK", "text/html; charset=utf-8", buildGatewayHtml());
    return;
  }

  if (cleanPath == "/generate_204" || cleanPath == "/gen_204" ||
      cleanPath == "/hotspot-detect.html" || cleanPath == "/connecttest.txt" ||
      cleanPath == "/ncsi.txt" || cleanPath == "/canonical.html" ||
      cleanPath == "/library/test/success.html" || cleanPath == "/redirect") {
    sendHttpRedirect(client, "http://" + hostDomain + ".lan/_portal");
    return;
  }

  sendHttpSimple(client, 404, "Not Found", "application/json", "{\"error\":\"Unknown gateway route\"}");
}

void handleHttpClient(WiFiClient& client) {
  client.setNoDelay(true);
  client.setTimeout(5000);

  ParsedHttpReq req;
  int errStatus = 0;
  if (readHttpRequest(client, req, 4000, errStatus)) {
    String cleanPath = req.path;
    int q = cleanPath.indexOf('?');
    if (q >= 0) cleanPath = cleanPath.substring(0, q);

    if (req.method == "OPTIONS" ||
        cleanPath.startsWith("/esp-api/") ||
        cleanPath == "/_gateway" || cleanPath == "/_portal" ||
        cleanPath == "/generate_204" || cleanPath == "/gen_204" ||
        cleanPath == "/hotspot-detect.html" || cleanPath == "/connecttest.txt" ||
        cleanPath == "/ncsi.txt" || cleanPath == "/canonical.html" ||
        cleanPath == "/library/test/success.html" || cleanPath == "/redirect") {
      handleGatewayLocalEndpoint(client, req);
    } else {
      HostEntry active;
      if (!getActiveHost(active)) {
        sendHttpSimple(client, 200, "OK", "text/html; charset=utf-8", buildGatewayHtml());
      } else if (tryServeOnboardCamDirect(client, req, active)) {
        // Served directly from ESP32-S3 PSRAM frame buffer
      } else if (active.isSerial) {
        proxyViaSerial(client, req);
      } else {
        proxyViaWifiHost(client, req, active);
      }
    }

    if (req.body) free(req.body);
  } else if (errStatus != 0) {
    sendHttpSimple(client, errStatus, httpReasonPhrase(errStatus), "text/plain", httpReasonPhrase(errStatus));
  }

  client.flush();
  vTaskDelay(pdMS_TO_TICKS(5));
  client.stop();
}

void httpWorkerTask(void* param) {
  while (true) {
    WiFiClient* clientPtr = nullptr;
    if (xQueueReceive(workerQueue, &clientPtr, portMAX_DELAY) == pdTRUE && clientPtr) {
      WiFiClient client = *clientPtr;
      delete clientPtr;
      handleHttpClient(client);
    }
  }
}

// ============================================================================
// Setup & Main Loop
// ============================================================================
void setup() {
  esp_log_level_set("*", ESP_LOG_NONE);
  Serial.setRxBufferSize(16384);
  Serial.setTxBufferSize(8192);
  Serial.begin(SERIAL_BAUD);
  delay(100);

  stateMutex      = xSemaphoreCreateMutex();
  serialTxMutex   = xSemaphoreCreateMutex();
  cacheMutex      = xSemaphoreCreateMutex();
  camBufMutex     = xSemaphoreCreateMutex();
  wasteMutex      = xSemaphoreCreateMutex();
  sortDecisionSem = xSemaphoreCreateBinary();
  wasteCmdQueue   = xQueueCreate(16, sizeof(WasteCommandMsg));
  rgbMutex        = xSemaphoreCreateMutex();
  workerQueue     = xQueueCreate(HTTP_QUEUE_LEN, sizeof(WiFiClient*));

  lastHostHandshakeMs = millis();
  writeStatusRgbColor(0, 0, 72); // Booting / connecting -> Blue
  xTaskCreatePinnedToCore(rgbStatusTask, "RgbStatus", 3072, nullptr, 1, nullptr, 0);

  latestCamBuf = (uint8_t*)allocBuf(MAX_CAM_FRAME_SZ);
  initSerialSlots();

  prefs.begin("livecam", true);
  hostDomain = sanitizeDomain(prefs.getString("domain", "prpwa"));
  prefs.end();
  apSsid = "PRPWA_P";
  apPassword = "";

  startSecuredSoftAP();
  dnsServer.setErrorReplyCode(DNSReplyCode::NoError);
  dnsServer.start(DNS_PORT, "*", apIP);
  MDNS.begin(hostDomain.c_str());
  MDNS.addService("http", "tcp", HTTP_PORT);

  httpServer.begin();
  httpServer.setNoDelay(true);

  xTaskCreatePinnedToCore(serialRxTask, "SerialRx", 8192, nullptr, 3, nullptr, 0);
  xTaskCreatePinnedToCore(cameraCaptureTask, "CamCap", 6144, nullptr, 2, nullptr, 0);
  xTaskCreatePinnedToCore(wasteControlTask, "WasteCtrl", 6144, nullptr, 2, nullptr, 1);
  for (int i = 0; i < MAX_HTTP_WORKERS; i++) {
    xTaskCreatePinnedToCore(httpWorkerTask, "HttpWorker", 8192, nullptr, 2, nullptr, 1);
  }

  pushStatusOverSerial();
}

uint32_t lastStatusPush = 0;

void loop() {
  dnsServer.processNextRequest();

  WiFiClient client = httpServer.accept();
  if (client) {
    WiFiClient* cCopy = new WiFiClient(client);
    if (xQueueSend(workerQueue, &cCopy, pdMS_TO_TICKS(50)) != pdTRUE) {
      delete cCopy;
      client.stop();
    }
  }

  if (millis() - lastStatusPush > 4000) {
    lastStatusPush = millis();
    bool anyOnline = false;
    xSemaphoreTake(stateMutex, portMAX_DELAY);
    pruneExpiredHostsLocked();
    anyOnline = serialHost.online;
    xSemaphoreGive(stateMutex);
    if (anyOnline) {
      pushStatusOverSerial();
    }
  }

  vTaskDelay(1);
}
