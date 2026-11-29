"""Press A and B within one debounce window: both presses must reach the main loop."""
from pathlib import Path
import re
import subprocess
import tempfile

source = (Path(__file__).resolve().parents[1] / "application/src/app_main.c").read_text()

def function(signature):
    start = source.index(signature)
    return source[start:source.index("\n}", start) + 2]

timers = "\n".join(re.findall(r"^APP_TIMER_DEF\(m_button\w*\);.*$", source, re.M))
functions = (function("static void button_pin_handler(") + function("static void timer_button_event_handle(")
             + function("static void button_init(void)"))

harness = r'''
#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#define NRF_LOG_INFO(...)
#define APP_ERROR_CHECK(e) assert((e) == 0)
#define APP_TIMER_TICKS(ms) (ms)
#define APP_TIMER_MODE_SINGLE_SHOT 0
#define BUTTON_1 10
#define BUTTON_2 11
#define NRF_GPIO_PIN_PULLDOWN 1
#define NRFX_GPIOTE_CONFIG_IN_SENSE_TOGGLE(x) {0}
typedef uint32_t nrf_drv_gpiote_pin_t;
typedef int nrf_gpiote_polarity_t;
typedef int ret_code_t;
typedef struct { int pull; } nrf_drv_gpiote_in_config_t;
typedef void (*nrf_drv_gpiote_evt_handler_t)(nrf_drv_gpiote_pin_t, nrf_gpiote_polarity_t);
typedef enum { DEVICE_MODE_NONE, DEVICE_MODE_TAG, DEVICE_MODE_READER } device_mode_t;
typedef enum { SettingsButtonDisable, SettingsButtonCycleSlot } settings_button_function_t;
/* app_timer2 semantics: starting a running timer is ignored and keeps its first context. */
typedef void (*app_timer_timeout_handler_t)(void *);
typedef struct { bool running; void *context; app_timer_timeout_handler_t handler; } app_timer_t;
typedef app_timer_t *app_timer_id_t;
#define APP_TIMER_DEF(name) static app_timer_t name##_data; static app_timer_id_t name = &name##_data
static app_timer_t *all_timers[4]; static int timer_count;
static ret_code_t app_timer_create(app_timer_id_t *id, int mode, app_timer_timeout_handler_t handler) {
    (void)mode; (*id)->handler = handler; all_timers[timer_count++] = *id; return 0;
}
static ret_code_t app_timer_start(app_timer_id_t id, uint32_t ticks, void *context) {
    (void)ticks; if (!id->running) { id->running = true; id->context = context; } return 0;
}
static void fire_timers(void) {
    for (int i = 0; i < timer_count; i++)
        if (all_timers[i]->running) { all_timers[i]->running = false; all_timers[i]->handler(all_timers[i]->context); }
}
static uint32_t app_timer_cnt_get(void) { return 0; }
static uint32_t app_timer_cnt_diff_compute(uint32_t a, uint32_t b) { return a - b; }
static int levels[16];
static int nrf_gpio_pin_read(nrf_drv_gpiote_pin_t pin) { return levels[pin]; }
static ret_code_t nrf_drv_gpiote_in_init(nrf_drv_gpiote_pin_t pin, nrf_drv_gpiote_in_config_t *c, nrf_drv_gpiote_evt_handler_t h) {
    (void)pin; (void)c; (void)h; return 0;
}
static void nrf_drv_gpiote_in_event_enable(nrf_drv_gpiote_pin_t pin, bool e) { (void)pin; (void)e; }
static device_mode_t get_device_mode(void) { return DEVICE_MODE_TAG; }
static settings_button_function_t settings_get_button_press_config(char b) { (void)b; return SettingsButtonCycleSlot; }
static uint16_t settings_get_long_press_threshold(void) { return 1000; }
static bool m_system_off_processing;
static uint32_t m_last_btn_press;
static bool m_is_a_btn_press, m_is_b_btn_press, m_is_a_btn_release, m_is_b_btn_release, m_is_btn_long_press;
'''

tests = r'''
static void edge(nrf_drv_gpiote_pin_t pin, int level) { levels[pin] = level; button_pin_handler(pin, 0); }

int main(void) {
    button_init();
    edge(BUTTON_2, 1);  /* A pressed */
    edge(BUTTON_1, 1);  /* B pressed before A's debounce expired */
    fire_timers();
    assert(m_is_a_btn_press && m_is_b_btn_press);
    edge(BUTTON_1, 0);
    edge(BUTTON_2, 0);
    fire_timers();
    assert(m_is_a_btn_release && m_is_b_btn_release);
    puts("Independent A/B button debounce: PASS");
    return 0;
}
'''

with tempfile.TemporaryDirectory(prefix="chamelab-buttons-") as directory:
    temp = Path(directory)
    (temp / "test.c").write_text(harness + timers + "\n" + functions + tests)
    binary = temp / "test"
    subprocess.run(["gcc", "-std=c99", "-O1", "-g", "-Wall", "-Wextra", "-Wno-unused-parameter",
                    "-fsanitize=address,undefined", "-fno-sanitize-recover=all",
                    str(temp / "test.c"), "-o", str(binary)], check=True)
    subprocess.run([str(binary)], check=True)
