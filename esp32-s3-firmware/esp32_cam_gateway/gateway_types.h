#pragma once
#include <Arduino.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>

struct HostEntry {
  bool     online;
  bool     isSerial;
  String   hostId;
  String   name;
  String   platform;
  String   ip;
  uint16_t port;
  String   routeSlug;
  String   buildId;
  String   sourceMode;   // "esp32" | "windows"
  bool     streamActive;
  bool     pinProtected;
  uint32_t lastSeenMs;
};

struct CacheEntry {
  bool     used;
  String   key;
  String   contentType;
  String   cacheControl;
  String   etag;
  bool     isGzip;
  uint8_t* data;
  size_t   size;
  uint32_t lastUsedMs;
};

struct SerialChunk {
  uint16_t     len;
  uint8_t*     data;
  SerialChunk* next;
};

struct SerialReqSlot {
  bool              active;
  uint32_t          reqId;
  SemaphoreHandle_t mutex;
  SemaphoreHandle_t headerSem;
  SemaphoreHandle_t dataSem;

  bool              headerReady;
  uint16_t          statusCode;
  uint32_t          totalBodyLen;
  String            contentType;
  String            contentEncoding;
  String            cacheControl;
  String            etag;

  bool              ended;
  bool              aborted;
  SerialChunk*      head;
  SerialChunk*      tail;
  size_t            queuedBytes;
};

struct ParsedHttpReq {
  String   method;
  String   path;
  String   host;
  String   authorization;
  String   contentType;
  String   acceptEncoding;
  String   connection;
  int      contentLength;
  String   rawHeadersForward;
  uint8_t* body;
  size_t   bodyLen;
};
