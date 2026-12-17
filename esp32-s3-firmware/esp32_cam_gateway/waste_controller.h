#pragma once

// ============================================================================
// Smart Waste Segregation Hardware Controller (Core 1 RTOS Task)
// Handles Servo (LEDC Ch2 / Timer1), ULN2003 Stepper, IR, Inductive Prox,
// Raindrop AO/DO, 3 Status LEDs, Buzzer, and AI Sort Cycle synchronization.
// ============================================================================

inline long wasteWrapPos(long p) {
  p %= WASTE_STEPS_PER_REV;
  if (p < 0) p += WASTE_STEPS_PER_REV;
  return p;
}

inline void wasteSaveValue(const char* key, long value) {
  Preferences wPrefs;
  wPrefs.begin("waste", false);
  wPrefs.putLong(key, (int32_t)value);
  wPrefs.end();
}

inline long wasteWrappedDist(long a, long b) {
  long d = labs(wasteWrapPos(a - b));
  if (d > WASTE_STEPS_PER_REV / 2) d = WASTE_STEPS_PER_REV - d;
  return d;
}

inline bool wasteHasBinOverlap(long minSep = 150) {
  return wasteWrappedDist(wasteBinPos[0], wasteBinPos[1]) < minSep ||
         wasteWrappedDist(wasteBinPos[0], wasteBinPos[2]) < minSep ||
         wasteWrappedDist(wasteBinPos[1], wasteBinPos[2]) < minSep;
}

inline void wasteUpdateActiveBinLabel(const char* unmatchedLabel = "CUSTOM") {
  wasteActiveBin = unmatchedLabel;
  for (int i = 0; i < 3; i++) {
    if (wasteCurrentPos == wasteBinPos[i]) {
      wasteActiveBin = WASTE_BIN_NAMES[i];
      return;
    }
  }
}

inline void wasteLoadSettings() {
  Preferences wPrefs;
  wPrefs.begin("waste", false);
  for (int i = 0; i < 3; i++) {
    wasteBinPos[i] = wasteWrapPos(wPrefs.getLong(WASTE_BIN_KEYS[i], (int32_t)WASTE_DEFAULT_BIN_POS[i]));
  }
  wasteCurrentPos = wasteWrapPos(wPrefs.getLong("pos", (int32_t)wasteBinPos[WASTE_DRY]));
  wPrefs.end();

  // Auto-recover if two bins accidentally collapsed to the same position (e.g., DRY == METAL)
  if (wasteHasBinOverlap(150)) {
    if (wasteWrappedDist(wasteBinPos[WASTE_WET], wasteBinPos[WASTE_METAL]) >= 300 &&
        (wasteWrappedDist(wasteBinPos[WASTE_DRY], wasteBinPos[WASTE_WET]) < 150 ||
         wasteWrappedDist(wasteBinPos[WASTE_DRY], wasteBinPos[WASTE_METAL]) < 150)) {
      long d1 = wasteWrapPos(wasteBinPos[WASTE_METAL] - wasteBinPos[WASTE_WET]);
      long cwMid = wasteWrapPos(wasteBinPos[WASTE_WET] + (d1 / 2));
      wasteBinPos[WASTE_DRY] = wasteWrapPos(cwMid + (WASTE_STEPS_PER_REV / 2));
      wasteSaveValue(WASTE_BIN_KEYS[WASTE_DRY], wasteBinPos[WASTE_DRY]);
    } else {
      for (int i = 0; i < 3; i++) {
        wasteBinPos[i] = WASTE_DEFAULT_BIN_POS[i];
        wasteSaveValue(WASTE_BIN_KEYS[i], wasteBinPos[i]);
      }
    }
  }
  wasteUpdateActiveBinLabel();
}

inline void wasteShowLed(int active) {
  wasteActiveLed = active;
  for (int i = 0; i < 3; i++) {
    // Keep GPIO 48 dedicated to the RMT WS2812 connection status RGB driver
    if (WASTE_LED_PINS[i] == WASTE_RGB_LED_PIN) continue;
    digitalWrite(WASTE_LED_PINS[i], i == active ? HIGH : LOW);
  }
}

inline void wasteBeep(int times, int onMs, int offMs) {
  for (int i = 0; i < times; i++) {
    digitalWrite(WASTE_BUZZER_PIN, HIGH);
    vTaskDelay(pdMS_TO_TICKS(onMs));
    digitalWrite(WASTE_BUZZER_PIN, LOW);
    if (offMs > 0) vTaskDelay(pdMS_TO_TICKS(offMs));
  }
}

inline void wasteWriteServoUs(int deg) {
  int clamped = constrain(deg, 0, 180);
  uint32_t pulseUs = (uint32_t)map(clamped, 0, 180, 500, 2400);
  uint32_t duty = (pulseUs * 16384UL) / 20000UL;
  ledcWriteChannel(2, duty);
}

inline bool wasteObjectPresent() {
  return digitalRead(WASTE_IR_PIN) == WASTE_IR_ACTIVE_LEVEL;
}

inline bool wasteMetalPresent() {
  return digitalRead(WASTE_PROX_PIN) == WASTE_PROX_ACTIVE_LEVEL;
}

inline int wasteReadRain(int samples) {
  long sum = 0;
  for (int i = 0; i < samples; i++) {
    sum += analogRead(WASTE_RAIN_AO_PIN);
    vTaskDelay(pdMS_TO_TICKS(2));
  }
  return (int)(sum / max(1, samples));
}

inline bool wasteIsWetNow(int* outAo = nullptr, bool* outDo = nullptr) {
  int ao = wasteReadRain(6);
  bool doWet = WASTE_USE_RAIN_DO && (digitalRead(WASTE_RAIN_DO_PIN) == LOW);
  bool analogWet = ao < (wasteRainBase - WASTE_RAIN_DROP_DELTA);
  if (outAo) *outAo = ao;
  if (outDo) *outDo = doWet;
  wasteLastRainAo = ao;
  wasteLastRainDo = doWet;
  return analogWet || doWet;
}

inline bool wastePresent() {
  return (WASTE_TRIGGER_ON_IR && wasteObjectPresent()) ||
         (WASTE_TRIGGER_ON_PROX && wasteMetalPresent());
}

inline void wasteSampleSensorsQuick() {
  wasteLastIr = wasteObjectPresent();
  wasteLastProx = wasteMetalPresent();
  wasteIsWetNow();
}

inline String buildWasteTelemetryJson(const char* reqId = nullptr, const char* trigger = nullptr, bool metalSeen = false, int wetCount = 0) {
  bool irNow = wasteLastIr;
  bool proxNow = wasteLastProx;
  int aoNow = wasteLastRainAo;
  bool doNow = wasteLastRainDo;
  bool rainWetNow = (aoNow < (wasteRainBase - WASTE_RAIN_DROP_DELTA)) || doNow;

  String j = "{";
  j += "\"ir\":" + String(irNow ? "true" : "false") + ",";
  j += "\"prox\":" + String(proxNow ? "true" : "false") + ",";
  j += "\"rainAo\":" + String(aoNow) + ",";
  j += "\"rainBase\":" + String(wasteRainBase) + ",";
  j += "\"rainDelta\":" + String(WASTE_RAIN_DROP_DELTA) + ",";
  j += "\"rainDo\":" + String(doNow ? "true" : "false") + ",";
  j += "\"rainWet\":" + String(rainWetNow ? "true" : "false") + ",";
  j += "\"lid\":" + String(wasteLidAngle) + ",";
  j += "\"pos\":" + String(wasteCurrentPos) + ",";
  j += "\"binDry\":" + String(wasteBinPos[WASTE_DRY]) + ",";
  j += "\"binWet\":" + String(wasteBinPos[WASTE_WET]) + ",";
  j += "\"binMetal\":" + String(wasteBinPos[WASTE_METAL]) + ",";
  j += "\"binOverlap\":" + String(wasteHasBinOverlap(150) ? "true" : "false") + ",";
  j += "\"activeBin\":\"" + jsonEscape(wasteActiveBin) + "\",";
  j += "\"led\":" + String(wasteActiveLed) + ",";
  j += "\"state\":\"" + jsonEscape(wasteStateStr) + "\",";
  j += "\"monitor\":" + String(wasteMonitorOn ? "true" : "false") + ",";
  j += "\"stations\":" + String(WiFi.softAPgetStationNum()) + ",";
  j += "\"metalSeen\":" + String(metalSeen ? "true" : "false") + ",";
  j += "\"wetCount\":" + String(wetCount);
  if (trigger != nullptr) {
    j += ",\"trigger\":\"" + jsonEscape(String(trigger)) + "\"";
  }
  if (reqId != nullptr) {
    j += ",\"requestId\":\"" + jsonEscape(String(reqId)) + "\"";
  }
  j += "}";
  return j;
}

inline void pushWasteTelemetry() {
  if (serialHost.online) {
    sendFrameStr(FT_SENSOR_TELEMETRY, buildWasteTelemetryJson());
  }
}

inline void wasteCaptureRainBaseline() {
  wasteRainBase = wasteReadRain(24);
  wasteRainWasWet = false;
  wasteSampleSensorsQuick();
  pushWasteTelemetry();
}

inline void wasteReleaseCoils() {
  if (!WASTE_RELEASE_COILS) return;
  digitalWrite(WASTE_STEP_IN1, LOW);
  digitalWrite(WASTE_STEP_IN2, LOW);
  digitalWrite(WASTE_STEP_IN3, LOW);
  digitalWrite(WASTE_STEP_IN4, LOW);
}

inline void wasteApplyStepperPhase(int stepIdx) {
  // Exact 4-phase full-step sequence matching Arduino Stepper(STEPS, IN1, IN3, IN2, IN4)
  switch (stepIdx & 3) {
    case 0: // 1010 on (IN1, IN3, IN2, IN4)
      digitalWrite(WASTE_STEP_IN1, HIGH);
      digitalWrite(WASTE_STEP_IN3, LOW);
      digitalWrite(WASTE_STEP_IN2, HIGH);
      digitalWrite(WASTE_STEP_IN4, LOW);
      break;
    case 1: // 0110
      digitalWrite(WASTE_STEP_IN1, LOW);
      digitalWrite(WASTE_STEP_IN3, HIGH);
      digitalWrite(WASTE_STEP_IN2, HIGH);
      digitalWrite(WASTE_STEP_IN4, LOW);
      break;
    case 2: // 0101
      digitalWrite(WASTE_STEP_IN1, LOW);
      digitalWrite(WASTE_STEP_IN3, HIGH);
      digitalWrite(WASTE_STEP_IN2, LOW);
      digitalWrite(WASTE_STEP_IN4, HIGH);
      break;
    case 3: // 1001
      digitalWrite(WASTE_STEP_IN1, HIGH);
      digitalWrite(WASTE_STEP_IN3, LOW);
      digitalWrite(WASTE_STEP_IN2, LOW);
      digitalWrite(WASTE_STEP_IN4, HIGH);
      break;
  }
}

inline void wasteStepChunked(long steps) {
  if (steps == 0) return;
  int dir = (steps > 0) ? 1 : -1;
  long remaining = labs(steps);
  while (remaining > 0) {
    if (dir > 0) {
      wasteStepNumber++;
      if (wasteStepNumber >= WASTE_STEPS_PER_REV) wasteStepNumber = 0;
    } else {
      if (wasteStepNumber <= 0) wasteStepNumber = WASTE_STEPS_PER_REV;
      wasteStepNumber--;
    }
    wasteApplyStepperPhase((int)(wasteStepNumber % 4));
    wasteCurrentPos = wasteWrapPos(wasteCurrentPos + dir);
    remaining--;
    vTaskDelay(pdMS_TO_TICKS(WASTE_STEP_INTERVAL_MS));
  }
}

inline void wasteJog(int steps) {
  wasteActiveBin = "MOVING";
  pushWasteTelemetry();
  wasteStepChunked(steps);
  wasteReleaseCoils();
  wasteSaveValue("pos", wasteCurrentPos);

  wasteUpdateActiveBinLabel("MANUAL");
  pushWasteTelemetry();
}

inline void wasteMoveLid(int target) {
  target = constrain(target, 0, 180);
  int dir = (target > wasteLidAngle) ? 1 : -1;
  while (wasteLidAngle != target) {
    wasteLidAngle += dir;
    wasteWriteServoUs(wasteLidAngle);
    vTaskDelay(pdMS_TO_TICKS(WASTE_LID_STEP_MS));
  }
  pushWasteTelemetry();
}

inline void wasteDropWaste() {
  wasteMoveLid(WASTE_LID_OPEN_ANGLE);
  vTaskDelay(pdMS_TO_TICKS(WASTE_LID_OPEN_HOLD_MS));
  wasteMoveLid(WASTE_LID_CLOSED_ANGLE);
}

inline void wasteMoveToPos(long target) {
  target = wasteWrapPos(target);
  long diff = wasteWrapPos(target - wasteCurrentPos);
  if (diff > WASTE_STEPS_PER_REV / 2) diff -= WASTE_STEPS_PER_REV;
  if (diff == 0) return;

  wasteActiveBin = "MOVING";
  pushWasteTelemetry();
  if (diff > 0) {
    wasteStepChunked(diff);
  } else {
    wasteStepChunked(diff - WASTE_BACKLASH_STEPS);
    wasteStepChunked(WASTE_BACKLASH_STEPS);
  }
  wasteCurrentPos = target;
  wasteReleaseCoils();
  wasteSaveValue("pos", wasteCurrentPos);
}

inline void wasteSaveBinPosition(int idx) {
  if (idx < 0 || idx > 2) return;
  for (int j = 0; j < 3; j++) {
    if (j != idx && wasteWrappedDist(wasteCurrentPos, wasteBinPos[j]) < 150) {
      // Reject accidental overwrite within 150 steps of another dustbin
      wasteBeep(3, 60, 60);
      pushWasteTelemetry();
      return;
    }
  }
  wasteBinPos[idx] = wasteCurrentPos;
  wasteSaveValue(WASTE_BIN_KEYS[idx], wasteCurrentPos);
  wasteActiveBin = WASTE_BIN_NAMES[idx];
  pushWasteTelemetry();
}

inline void wasteResetDefaults() {
  for (int i = 0; i < 3; i++) {
    wasteBinPos[i] = WASTE_DEFAULT_BIN_POS[i];
    wasteSaveValue(WASTE_BIN_KEYS[i], wasteBinPos[i]);
  }
  wasteCurrentPos = wasteBinPos[WASTE_DRY];
  wasteSaveValue("pos", wasteCurrentPos);
  wasteActiveBin = "DRY";
  sortAborted = true;
  pushWasteTelemetry();
}

inline void enqueueWasteCommand(WasteCmdType type, int arg) {
  if (!wasteCmdQueue) return;
  WasteCommandMsg msg = { type, arg };
  xQueueSend(wasteCmdQueue, &msg, 0);
}

inline void handleWasteCmdJson(const String& json) {
  String cmd = extractJsonString(json, "cmd", "");
  if (cmd == "sort_now") {
    enqueueWasteCommand(WCMD_SORT_NOW, 0);
  } else if (cmd == "rain_baseline") {
    enqueueWasteCommand(WCMD_RAIN_BASELINE, 0);
  } else if (cmd == "jog") {
    int steps = extractJsonInt(json, "steps", 0);
    if (steps != 0) enqueueWasteCommand(WCMD_JOG, steps);
  } else if (cmd == "save_bin") {
    int bin = extractJsonInt(json, "bin", 0);
    enqueueWasteCommand(WCMD_SAVE_BIN, constrain(bin, 0, 2));
  } else if (cmd == "goto_bin") {
    int bin = extractJsonInt(json, "bin", 0);
    enqueueWasteCommand(WCMD_GOTO_BIN, constrain(bin, 0, 2));
  } else if (cmd == "lid") {
    bool open = extractJsonBool(json, "open", false);
    enqueueWasteCommand(WCMD_LID, open ? 1 : 0);
  } else if (cmd == "reset_bins") {
    enqueueWasteCommand(WCMD_RESET_BINS, 0);
  } else if (cmd == "set_monitor") {
    bool en = extractJsonBool(json, "enabled", true);
    enqueueWasteCommand(WCMD_SET_MONITOR, en ? 1 : 0);
  } else if (cmd == "status") {
    enqueueWasteCommand(WCMD_STATUS, 0);
  }
}

inline void handleSortCommandJson(const String& json) {
  String reqId = extractJsonString(json, "requestId", "");
  String cls   = extractJsonString(json, "targetClass", "DRY");
  cls.toUpperCase();

  int bin = WASTE_DRY;
  if (cls == "WET") bin = WASTE_WET;
  else if (cls == "METAL" || cls == "EWASTE") bin = WASTE_METAL;

  xSemaphoreTake(wasteMutex, portMAX_DELAY);
  if (reqId.length() == 0 || reqId == pendingSortReqId) {
    aiDecisionBin = bin;
    xSemaphoreGive(sortDecisionSem);
  }
  xSemaphoreGive(wasteMutex);
}

inline void processPendingWasteQueue() {
  WasteCommandMsg msg;
  while (wasteCmdQueue && xQueueReceive(wasteCmdQueue, &msg, 0) == pdTRUE) {
    switch (msg.type) {
      case WCMD_RAIN_BASELINE: wasteCaptureRainBaseline(); break;
      case WCMD_JOG:           wasteJog(msg.arg); break;
      case WCMD_SAVE_BIN:      wasteSaveBinPosition(msg.arg); break;
      case WCMD_GOTO_BIN:
        wasteMoveToPos(wasteBinPos[constrain(msg.arg, 0, 2)]);
        wasteActiveBin = WASTE_BIN_NAMES[constrain(msg.arg, 0, 2)];
        pushWasteTelemetry();
        break;
      case WCMD_LID:
        wasteMoveLid(msg.arg ? WASTE_LID_OPEN_ANGLE : WASTE_LID_CLOSED_ANGLE);
        break;
      case WCMD_RESET_BINS:    wasteResetDefaults(); break;
      case WCMD_SET_MONITOR:
        wasteMonitorOn = (msg.arg != 0);
        pushWasteTelemetry();
        break;
      case WCMD_STATUS:
        wasteSampleSensorsQuick();
        pushWasteTelemetry();
        break;
      case WCMD_SORT_NOW:
        // Handled separately when idle
        break;
    }
  }
}

inline void runSortCycle(const char* triggerSource) {
  uint32_t cycleStart = millis();
  sortAborted = false;
  wasteStateStr = "CAPTURING";
  pushWasteTelemetry();
  wasteBeep(1, 80, 0);

  bool metalSeen = (strcmp(triggerSource, "PROX") == 0);
  int wetCount = (strcmp(triggerSource, "RAIN") == 0) ? 3 : 0;
  uint32_t winMs = serialHost.online ? WASTE_ANALYSE_MS_AI : WASTE_ANALYSE_MS_LOCAL;
  uint32_t sampleStart = millis();
  while (millis() - sampleStart < winMs) {
    wasteSampleSensorsQuick();
    if (wasteLastProx) metalSeen = true;
    if ((wasteLastRainAo < (wasteRainBase - WASTE_RAIN_DROP_DELTA)) || wasteLastRainDo) {
      wetCount++;
    }
    vTaskDelay(pdMS_TO_TICKS(25));
  }

  int chosenType = WASTE_DRY;
  String reqId = "srt-" + String(millis());

  if (serialHost.online) {
    wasteStateStr = "AI_WAIT";
    xSemaphoreTake(wasteMutex, portMAX_DELAY);
    pendingSortReqId = reqId;
    aiDecisionBin = -1;
    xSemaphoreTake(sortDecisionSem, 0);
    xSemaphoreGive(wasteMutex);

    sendFrameStr(FT_SORT_REQUEST, buildWasteTelemetryJson(reqId.c_str(), triggerSource, metalSeen, wetCount));
    pushWasteTelemetry();

    if (xSemaphoreTake(sortDecisionSem, pdMS_TO_TICKS(WASTE_AI_WAIT_TMO_MS)) == pdTRUE) {
      xSemaphoreTake(wasteMutex, portMAX_DELAY);
      if (aiDecisionBin >= 0 && aiDecisionBin <= 2) {
        chosenType = aiDecisionBin;
      }
      xSemaphoreGive(wasteMutex);
    } else {
      // Fallback to local hardware rules if Windows AI timed out
      if (metalSeen) chosenType = WASTE_METAL;
      else if (wetCount >= 3) chosenType = WASTE_WET;
      else chosenType = WASTE_DRY;
    }
  } else {
    if (metalSeen) chosenType = WASTE_METAL;
    else if (wetCount >= 3) chosenType = WASTE_WET;
    else chosenType = WASTE_DRY;
  }

  wasteStateStr = "SORTING";
  wasteActiveBin = WASTE_BIN_NAMES[chosenType];
  wasteShowLed(chosenType);
  pushWasteTelemetry();
  wasteBeep(chosenType + 1, 120, 120);

  wasteMoveToPos(wasteBinPos[chosenType]);
  wasteActiveBin = WASTE_BIN_NAMES[chosenType];
  pushWasteTelemetry();
  vTaskDelay(pdMS_TO_TICKS(WASTE_SETTLE_MS));

  wasteDropWaste();
  vTaskDelay(pdMS_TO_TICKS(350));

  bool cleared = !wastePresent();
  if (!cleared) {
    wasteDropWaste();
    vTaskDelay(pdMS_TO_TICKS(350));
    cleared = !wastePresent();
  }

  if (!cleared) {
    wasteStateStr = "STUCK";
    pushWasteTelemetry();
    uint32_t stuckStart = millis();
    while (wastePresent() && !sortAborted && (millis() - stuckStart < 20000)) {
      wasteBeep(2, 250, 150);
      vTaskDelay(pdMS_TO_TICKS(1000));
      processPendingWasteQueue();
      wasteSampleSensorsQuick();
    }
    cleared = !wastePresent();
  }

  vTaskDelay(pdMS_TO_TICKS(900));
  wasteShowLed(-1);
  wasteSampleSensorsQuick();
  wasteRainWasWet = (wasteLastRainAo < (wasteRainBase - WASTE_RAIN_DROP_DELTA)) || wasteLastRainDo;

  uint32_t elapsed = millis() - cycleStart;
  if (serialHost.online) {
    String resJson = "{";
    resJson += "\"requestId\":\"" + jsonEscape(reqId) + "\",";
    resJson += "\"executedClass\":\"" + String(WASTE_BIN_NAMES[chosenType]) + "\",";
    resJson += "\"cleared\":" + String(cleared ? "true" : "false") + ",";
    resJson += "\"postIr\":" + String(wasteLastIr ? "true" : "false") + ",";
    resJson += "\"postRainWet\":" + String(wasteRainWasWet ? "true" : "false") + ",";
    resJson += "\"elapsedMs\":" + String(elapsed);
    resJson += "}";
    sendFrameStr(FT_SORT_RESULT, resJson);
  }

  // Always park back at default DRY bin after throwing WET or METAL so idle & reboots stay home-aligned
  if (!sortAborted && (chosenType != WASTE_DRY || wasteCurrentPos != wasteBinPos[WASTE_DRY])) {
    if (wasteLidAngle != WASTE_LID_CLOSED_ANGLE) {
      wasteMoveLid(WASTE_LID_CLOSED_ANGLE);
    }
    wasteStateStr = "HOMING";
    pushWasteTelemetry();
    wasteMoveToPos(wasteBinPos[WASTE_DRY]);
    vTaskDelay(pdMS_TO_TICKS(WASTE_SETTLE_MS));
    wasteSampleSensorsQuick();
    wasteRainWasWet = (wasteLastRainAo < (wasteRainBase - WASTE_RAIN_DROP_DELTA)) || wasteLastRainDo;
  }

  wasteUpdateActiveBinLabel();
  wasteSaveValue("pos", wasteCurrentPos);
  wasteStateStr = "IDLE";
  pushWasteTelemetry();
}

inline void wasteControlTask(void* param) {
  pinMode(WASTE_STEP_IN1, OUTPUT);
  pinMode(WASTE_STEP_IN2, OUTPUT);
  pinMode(WASTE_STEP_IN3, OUTPUT);
  pinMode(WASTE_STEP_IN4, OUTPUT);
  for (int i = 0; i < 3; i++) {
    if (WASTE_LED_PINS[i] == WASTE_RGB_LED_PIN) continue;
    pinMode(WASTE_LED_PINS[i], OUTPUT);
    digitalWrite(WASTE_LED_PINS[i], LOW);
  }
  pinMode(WASTE_BUZZER_PIN, OUTPUT);
  digitalWrite(WASTE_BUZZER_PIN, LOW);
  pinMode(WASTE_IR_PIN, INPUT_PULLUP);
  pinMode(WASTE_PROX_PIN, INPUT_PULLUP);
  pinMode(WASTE_RAIN_DO_PIN, INPUT_PULLUP);
  pinMode(WASTE_RAIN_AO_PIN, INPUT);
  analogReadResolution(12);
  (void)analogRead(WASTE_RAIN_AO_PIN); // Initialize ADC channel before per-pin attenuation in ESP32 core 3.3.x
  analogSetPinAttenuation(WASTE_RAIN_AO_PIN, ADC_11db);

  // Servo uses LEDC Channel 2 (Timer 1), strictly isolated from Camera XCLK (Channel 0 / Timer 0).
  ledcAttachChannel(WASTE_SERVO_PIN, 50, 14, 2);
  wasteWriteServoUs(WASTE_LID_CLOSED_ANGLE);
  wasteLidAngle = WASTE_LID_CLOSED_ANGLE;

  wasteReleaseCoils();
  wasteLoadSettings();

  for (int i = 0; i < 3; i++) {
    wasteShowLed(i);
    vTaskDelay(pdMS_TO_TICKS(180));
  }
  wasteShowLed(-1);
  wasteBeep(2, 80, 80);

  wasteCaptureRainBaseline();

  uint32_t lastTelemMs = 0;
  bool prevIr = false;
  bool prevProx = false;
  bool prevWet = false;

  while (true) {
    // Process queued commands (including explicit sort_now)
    WasteCommandMsg msg;
    while (wasteCmdQueue && xQueueReceive(wasteCmdQueue, &msg, 0) == pdTRUE) {
      if (msg.type == WCMD_SORT_NOW) {
        runSortCycle("MANUAL");
      } else {
        switch (msg.type) {
          case WCMD_RAIN_BASELINE: wasteCaptureRainBaseline(); break;
          case WCMD_JOG:           wasteJog(msg.arg); break;
          case WCMD_SAVE_BIN:      wasteSaveBinPosition(msg.arg); break;
          case WCMD_GOTO_BIN:
            wasteMoveToPos(wasteBinPos[constrain(msg.arg, 0, 2)]);
            wasteActiveBin = WASTE_BIN_NAMES[constrain(msg.arg, 0, 2)];
            pushWasteTelemetry();
            break;
          case WCMD_LID:
            wasteMoveLid(msg.arg ? WASTE_LID_OPEN_ANGLE : WASTE_LID_CLOSED_ANGLE);
            break;
          case WCMD_RESET_BINS:    wasteResetDefaults(); break;
          case WCMD_SET_MONITOR:
            wasteMonitorOn = (msg.arg != 0);
            pushWasteTelemetry();
            break;
          case WCMD_STATUS:
            wasteSampleSensorsQuick();
            pushWasteTelemetry();
            break;
          default: break;
        }
      }
    }

    wasteSampleSensorsQuick();
    bool wetNow = (wasteLastRainAo < (wasteRainBase - WASTE_RAIN_DROP_DELTA)) || wasteLastRainDo;
    if (!wetNow) wasteRainWasWet = false;

    uint32_t now = millis();
    bool edgeChanged = (wasteLastIr != prevIr) || (wasteLastProx != prevProx) || (wetNow != prevWet);
    if (edgeChanged || (now - lastTelemMs >= (wasteMonitorOn ? 180 : 350))) {
      lastTelemMs = now;
      prevIr = wasteLastIr;
      prevProx = wasteLastProx;
      prevWet = wetNow;
      pushWasteTelemetry();
    }

    if (WASTE_TRIGGER_ON_RAIN && wetNow && !wasteRainWasWet) {
      vTaskDelay(pdMS_TO_TICKS(100));
      if (wasteIsWetNow()) {
        runSortCycle("RAIN");
        continue;
      }
    }

    if (wastePresent()) {
      bool preProx = wasteMetalPresent();
      vTaskDelay(pdMS_TO_TICKS(WASTE_IR_DEBOUNCE_MS));
      bool trigProx = preProx || wasteMetalPresent();
      if (trigProx || wasteObjectPresent()) {
        runSortCycle(trigProx ? "PROX" : "IR");
        continue;
      }
    }

    vTaskDelay(pdMS_TO_TICKS(25));
  }
}
