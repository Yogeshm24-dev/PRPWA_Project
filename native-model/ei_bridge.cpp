#include <chrono>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <thread>

#include "edge-impulse-sdk/classifier/ei_run_classifier.h"

namespace {
std::mutex g_inferMutex;
const auto g_startTime = std::chrono::steady_clock::now();
const uint8_t* g_activeRgb = nullptr;
size_t g_activePixelCount = 0;

int get_rgb_signal_data(size_t offset, size_t length, float* out_ptr) {
    if (!g_activeRgb || offset + length > g_activePixelCount) {
        return EIDSP_OUT_OF_MEM;
    }
    for (size_t i = 0; i < length; i++) {
        size_t px = (offset + i) * 3;
        uint32_t packed = ((uint32_t)g_activeRgb[px] << 16) |
                          ((uint32_t)g_activeRgb[px + 1] << 8) |
                          (uint32_t)g_activeRgb[px + 2];
        out_ptr[i] = static_cast<float>(packed);
    }
    return EIDSP_OK;
}
}  // namespace

// Edge Impulse porting layer implementations for Windows x64 DLL
EI_IMPULSE_ERROR ei_run_impulse_check_canceled() {
    return EI_IMPULSE_OK;
}

EI_IMPULSE_ERROR ei_sleep(int32_t time_ms) {
    if (time_ms > 0) {
        std::this_thread::sleep_for(std::chrono::milliseconds(time_ms));
    }
    return EI_IMPULSE_OK;
}

uint64_t ei_read_timer_ms() {
    auto now = std::chrono::steady_clock::now();
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::milliseconds>(now - g_startTime).count());
}

uint64_t ei_read_timer_us() {
    auto now = std::chrono::steady_clock::now();
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::microseconds>(now - g_startTime).count());
}

void ei_serial_set_baudrate(int) {}
void ei_putchar(char c) { std::putchar(c); }
char ei_getchar(void) { return 0; }

void ei_printf(const char* format, ...) {
    va_list args;
    va_start(args, format);
    std::vfprintf(stderr, format, args);
    va_end(args);
}

void ei_printf_float(float f) {
    std::fprintf(stderr, "%f", f);
}

void* ei_malloc(size_t size) {
    return std::malloc(size);
}

void* ei_calloc(size_t nitems, size_t size) {
    return std::calloc(nitems, size);
}

void ei_free(void* ptr) {
    std::free(ptr);
}

#if defined(__cplusplus) && EI_C_LINKAGE == 1
extern "C" {
#endif
void DebugLog(const char* s) {
    if (s) {
        std::fputs(s, stderr);
    }
}
#if defined(__cplusplus) && EI_C_LINKAGE == 1
}
#endif

namespace tflite {
TfLiteRegistration* Register_ETHOSU() { return nullptr; }
const char* GetString_ETHOSU() { return "ETHOSU_STUB"; }
}  // namespace tflite

extern "C" {
__declspec(dllexport) int ei_model_info(int* outWidth, int* outHeight, int* outLabelCount) {
    if (outWidth) *outWidth = EI_CLASSIFIER_INPUT_WIDTH;
    if (outHeight) *outHeight = EI_CLASSIFIER_INPUT_HEIGHT;
    if (outLabelCount) *outLabelCount = EI_CLASSIFIER_LABEL_COUNT;
    return 0;
}

__declspec(dllexport) int ei_model_classify_rgb(
    const uint8_t* rgb24,
    int byteLen,
    float* outProbs3,
    int* outTimingMs) {
    if (!rgb24 || !outProbs3) {
        return -1;
    }

    const size_t expectedPixels = static_cast<size_t>(EI_CLASSIFIER_RAW_SAMPLE_COUNT);
    const size_t expectedBytes = expectedPixels * 3;
    if (static_cast<size_t>(byteLen) < expectedBytes) {
        return -2;
    }

    std::lock_guard<std::mutex> lock(g_inferMutex);
    g_activeRgb = rgb24;
    g_activePixelCount = expectedPixels;

    signal_t signal;
    signal.total_length = expectedPixels;
    signal.get_data = &get_rgb_signal_data;

    ei_impulse_result_t result = {0};
    EI_IMPULSE_ERROR err = run_classifier(&signal, &result, false);

    g_activeRgb = nullptr;
    g_activePixelCount = 0;

    if (err != EI_IMPULSE_OK) {
        return static_cast<int>(err);
    }

    for (size_t ix = 0; ix < EI_CLASSIFIER_LABEL_COUNT && ix < 3; ix++) {
        outProbs3[ix] = result.classification[ix].value;
    }
    if (outTimingMs) {
        *outTimingMs = result.timing.dsp + result.timing.classification;
    }
    return 0;
}
}
