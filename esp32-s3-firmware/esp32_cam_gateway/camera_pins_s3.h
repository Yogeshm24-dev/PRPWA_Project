#pragma once

struct S3CamPinPreset {
  const char* name;
  int pwdn;
  int reset;
  int xclk;
  int siod;
  int sioc;
  int y2;
  int y3;
  int y4;
  int y5;
  int y6;
  int y7;
  int y8;
  int y9;
  int vsync;
  int href;
  int pclk;
  int led;
  bool vflip;
};

static const S3CamPinPreset S3_PIN_EYE      = { "ESP32S3_EYE/Freenove", -1, -1, 15,  4,  5, 11,  9,  8, 10, 12, 18, 17, 16,  6,  7, 13, -1, true };
static const S3CamPinPreset S3_PIN_LCD      = { "ESP32S3_CAM_LCD",      -1, -1, 40, 17, 18, 13, 47, 14,  3, 12, 42, 41, 39, 21, 38, 11, -1, false };
static const S3CamPinPreset S3_PIN_XIAO     = { "XIAO_ESP32S3",         -1, -1, 10, 40, 39, 15, 17, 18, 16, 14, 12, 11, 48, 38, 47, 13, 21, false };
static const S3CamPinPreset S3_PIN_M5_CAMS3 = { "M5Stack_CamS3",        -1, 21, 11, 17, 41,  6, 15, 16,  7,  5, 10,  4, 13, 42, 18, 12, 14, false };
static const S3CamPinPreset S3_PIN_DFROBOT  = { "DFRobot_FireBeetle2",  -1, -1, 45,  1,  2, 39, 40, 41,  4,  7,  8, 46, 48,  6, 42,  5, -1, false };

#if defined(CAMERA_MODEL_ESP32S3_EYE)
  static const S3CamPinPreset* S3_TRY_LIST[] = { &S3_PIN_EYE };
#elif defined(CAMERA_MODEL_ESP32S3_CAM_LCD)
  static const S3CamPinPreset* S3_TRY_LIST[] = { &S3_PIN_LCD };
#elif defined(CAMERA_MODEL_XIAO_ESP32S3)
  static const S3CamPinPreset* S3_TRY_LIST[] = { &S3_PIN_XIAO };
#elif defined(CAMERA_MODEL_M5STACK_CAMS3_UNIT)
  static const S3CamPinPreset* S3_TRY_LIST[] = { &S3_PIN_M5_CAMS3 };
#elif defined(CAMERA_MODEL_DFRobot_FireBeetle2_ESP32S3)
  static const S3CamPinPreset* S3_TRY_LIST[] = { &S3_PIN_DFROBOT };
#else
  // CAMERA_MODEL_AUTO
  static const S3CamPinPreset* S3_TRY_LIST[] = { &S3_PIN_EYE, &S3_PIN_LCD, &S3_PIN_XIAO, &S3_PIN_M5_CAMS3, &S3_PIN_DFROBOT };
#endif
