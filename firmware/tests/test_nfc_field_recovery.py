"""HF field handling of the real NFCT callback: recovery from an unfinished reply and HFXO balance."""
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1] / "application/src/rfid/nfctag/hf"
nfc_14a = (root / "nfc_14a.c").read_text()
nfc_mf1 = (root / "nfc_mf1.c").read_text()

def function(source, signature):
    start = source.index(signature)
    return source[start:source.index("\n}", start) + 2]

callback = function(nfc_14a, "void nfc_tag_14a_event_callback(")
sense = function(nfc_14a, "void nfc_tag_14a_sense_switch(bool enable)")
field_off = function(nfc_mf1, "void nfc_tag_mf1_set_field_off_do_reset(bool enable)")
hfclk = (function(nfc_14a, "static inline void nfc_14a_hfclk_request(void)")
         + function(nfc_14a, "static inline void nfc_14a_hfclk_release(void)")
         if "nfc_14a_hfclk_request" in nfc_14a else
         "static void nfc_14a_hfclk_request(void) {}\nstatic void nfc_14a_hfclk_release(void) {}\n")

harness = r'''
#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#define NRF_LOG_INFO(...)
#define NRF_LOG_ERROR(...)
#define NRFX_SUCCESS 0
#define RGB_GREEN 1
#define MAX_NFC_TX_BUFFER_SIZE 64
#define NFCT_TXD_AMOUNT_TXDATABYTES_Pos 3
#define NFCT_TXD_AMOUNT_TXDATABYTES_Msk (0x1FFu << 3)
#define NRF52840_XXAA 1
typedef enum { NRFX_NFCT_EVT_FIELD_DETECTED, NRFX_NFCT_EVT_FIELD_LOST, NRFX_NFCT_EVT_TX_FRAMESTART,
               NRFX_NFCT_EVT_TX_FRAMEEND, NRFX_NFCT_EVT_RX_FRAMEEND, NRFX_NFCT_EVT_ERROR } nrfx_nfct_evt_id_t;
typedef enum { NRFX_NFCT_ERROR_FRAMEDELAYTIMEOUT, NRFX_NFCT_ERROR_NUM } nrfx_nfct_error_t;
typedef struct { nrfx_nfct_evt_id_t evt_id; struct { struct { nrfx_nfct_error_t reason; } error; } params; } nrfx_nfct_evt_t;
typedef struct { uint32_t rxtx_int_mask; void (*cb)(nrfx_nfct_evt_t const *); } nrfx_nfct_config_t;
enum { NRFX_NFCT_STATE_ACTIVATED };
enum { NFC_TAG_STATE_14A_IDLE, NFC_TAG_STATE_14A_ACTIVE };
static struct { struct { uint32_t AMOUNT; } TXD; } nfct, *NRF_NFCT = &nfct;
static int hfclk_held, resets, rx_enables, replies;
static uint32_t sd_clock_hfclk_request(void) { hfclk_held++; return 0; }
static uint32_t sd_clock_hfclk_release(void) { hfclk_held--; return 0; }
static void nrf_nfct_reset(void) { resets++; }
static void nfc_fdt_reset(void) {}
#define NRFX_NFCT_RX_BYTES rx_enables++;
#define TAG_FIELD_LED_ON()
#define TAG_FIELD_LED_OFF()
static void set_slot_light_color(int c) { (void)c; }
static void sleep_timer_stop(void) {}
static void sleep_timer_start(int t) { (void)t; }
static int settings_get_sleep_timeout(void) { return 5; }
static void nrfx_nfct_autocolres_disable(void) {}
static void nrfx_nfct_state_force(int s) { (void)s; }
static int nrfx_nfct_init(nrfx_nfct_config_t const *c) { (void)c; return 0; }
static void nrfx_nfct_enable(void) {}
static void nrfx_nfct_uninit(void) {}
static volatile bool g_is_tag_emulating;
static bool g_usb_led_marquee_enable;
static volatile bool m_is_responded;
static bool reset_if_field_lost;
static int m_tag_state_14a;
static void (*m_tx_sniff_cb)(uint8_t *, uint32_t);
static uint8_t m_nfc_tx_buffer[MAX_NFC_TX_BUFFER_SIZE], m_nfc_rx_buffer[64];
static void nfc_tag_14a_data_process(uint8_t *p) { (void)p; if (replies) { m_is_responded = true; } }
static void nfc_tag_14a_set_reset_enable(bool enable) { reset_if_field_lost = enable; }
static struct { struct { bool field_off_do_reset; } config; } info, *m_tag_information = &info;
static volatile bool m_hf_hfclk_requested;
'''

tests = r'''
static void event(nrfx_nfct_evt_id_t id) { nrfx_nfct_evt_t e = { .evt_id = id }; nfc_tag_14a_event_callback(&e); }

int main(void) {
    /* A reply started and the reader left before TX_FRAMEEND: the peripheral is reset. */
    event(NRFX_NFCT_EVT_FIELD_DETECTED);
    replies = 1;
    event(NRFX_NFCT_EVT_RX_FRAMEEND);
    event(NRFX_NFCT_EVT_FIELD_LOST);
    assert(resets == 1 && !m_is_responded);

    /* A finished reply does not reset without field_off_do_reset. */
    event(NRFX_NFCT_EVT_FIELD_DETECTED);
    event(NRFX_NFCT_EVT_RX_FRAMEEND);
    event(NRFX_NFCT_EVT_TX_FRAMEEND);
    event(NRFX_NFCT_EVT_FIELD_LOST);
    assert(resets == 1);

    /* The emulator setting takes effect at once, not only after the slot reloads. */
    nfc_tag_mf1_set_field_off_do_reset(true);
    event(NRFX_NFCT_EVT_FIELD_DETECTED);
    event(NRFX_NFCT_EVT_FIELD_LOST);
    assert(resets == 2);

    /* HFXO stays requested only while a field is present, also when sensing stops mid-field. */
    assert(hfclk_held == 0);
    event(NRFX_NFCT_EVT_FIELD_DETECTED);
    event(NRFX_NFCT_EVT_FIELD_DETECTED);
    assert(hfclk_held == 1);
    nfc_tag_14a_sense_switch(true);
    nfc_tag_14a_sense_switch(false);
    assert(hfclk_held == 0);
    event(NRFX_NFCT_EVT_FIELD_LOST);
    assert(hfclk_held == 0);
    puts("NFCT field recovery and HFXO balance: PASS");
    return 0;
}
'''

prefix = "static enum  {\n    NFC_SENSE_STATE_NONE,"
sense_state = nfc_14a[nfc_14a.index(prefix):nfc_14a.index("m_nfc_sense_state = NFC_SENSE_STATE_NONE;") + len("m_nfc_sense_state = NFC_SENSE_STATE_NONE;")]

with tempfile.TemporaryDirectory(prefix="chamelab-nfct-") as directory:
    temp = Path(directory)
    (temp / "test.c").write_text(harness + hfclk + sense_state + "\n" + callback + sense + field_off + tests)
    binary = temp / "test"
    subprocess.run(["gcc", "-std=c99", "-O1", "-g", "-Wall", "-Wextra", "-Wno-unused-parameter", "-Wno-unused-function",
                    "-fsanitize=address,undefined", "-fno-sanitize-recover=all",
                    str(temp / "test.c"), "-o", str(binary)], check=True)
    subprocess.run([str(binary)], check=True)
