#pragma once
#include <Arduino.h>

// ============================================================================
// Smart Waste Segregation Pin Map (Remapped for ESP32-S3-WROOM-CAM S3_PIN_EYE)
// Onboard Camera uses GPIO: 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15, 16, 17, 18
// PSRAM OPI uses GPIO:      33..37   |  USB / UART0 uses GPIO: 19, 20, 43, 44
// ============================================================================
static const int WASTE_SERVO_PIN     = 21; // Lid Servo signal (LEDC Ch2 / Timer1)
static const int WASTE_STEP_IN1      = 38; // ULN2003 IN1
static const int WASTE_STEP_IN2      = 39; // ULN2003 IN2
static const int WASTE_STEP_IN3      = 40; // ULN2003 IN3
static const int WASTE_STEP_IN4      = 41; // ULN2003 IN4
static const int WASTE_RAIN_AO_PIN   = 1;  // Raindrop module AO (ADC1_CH0 - safe with Wi-Fi)
static const int WASTE_RAIN_DO_PIN   = 14; // Raindrop module DO (optional)
static const int WASTE_IR_PIN        = 42; // IR sensor OUT (active LOW)
static const int WASTE_PROX_PIN      = 3;  // Inductive prox sensor OUT (active LOW)
static const int WASTE_BUZZER_PIN    = 2;  // Buzzer (+ via 100 ohm)
static const int WASTE_RGB_LED_PIN   = 48; // Onboard WS2812 RGB status LED (PIN_RGB_LED = 48)
static const int WASTE_LED_PINS[3]   = { 47, 48, 45 }; // DRY, WET (shared/reserved by RGB 48), METAL

// Mechanics & Sensor Tuning (matching Smart Waste Segregation v2)
static const int  WASTE_LID_OPEN_ANGLE       = 0;
static const int  WASTE_LID_CLOSED_ANGLE     = 112;
static const int  WASTE_LID_STEP_MS          = 10;
static const uint32_t WASTE_LID_OPEN_HOLD_MS = 2500;

static const int  WASTE_STEPS_PER_REV        = 2038;
static const int  WASTE_STEP_INTERVAL_MS     = 3; // ~10 RPM smooth yielding rotation
static const int  WASTE_BACKLASH_STEPS       = 12;
static const bool WASTE_RELEASE_COILS        = true;
static const uint32_t WASTE_SETTLE_MS        = 400;

static const bool WASTE_TRIGGER_ON_IR        = true;
static const bool WASTE_TRIGGER_ON_PROX      = true;
static const bool WASTE_TRIGGER_ON_RAIN      = true;

static const int  WASTE_IR_ACTIVE_LEVEL      = LOW;
static const int  WASTE_PROX_ACTIVE_LEVEL    = LOW;
static const int  WASTE_RAIN_DROP_DELTA      = 200;
static const bool WASTE_USE_RAIN_DO          = true;
static const uint32_t WASTE_IR_DEBOUNCE_MS   = 200;
static const uint32_t WASTE_ANALYSE_MS_LOCAL = 1500;
static const uint32_t WASTE_ANALYSE_MS_AI    = 650;
static const uint32_t WASTE_AI_WAIT_TMO_MS   = 2800;

enum WasteBinType {
  WASTE_DRY = 0,
  WASTE_WET = 1,
  WASTE_METAL = 2
};

static const char* WASTE_BIN_NAMES[3] = { "DRY", "WET", "METAL" };
static const char* WASTE_BIN_KEYS[3]  = { "dry", "wet", "metal" };
static const long  WASTE_DEFAULT_BIN_POS[3] = { 0, 679, 1359 };
