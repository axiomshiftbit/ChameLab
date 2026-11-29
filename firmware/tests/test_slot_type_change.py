"""Changing an inactive slot's type must not replace the active slot's emulated data."""
from pathlib import Path
import subprocess
import tempfile

source = (Path(__file__).resolve().parents[1] / "application/src/rfid/nfctag/tag_emulation.c").read_text()

def function(signature):
    start = source.index(signature)
    return source[start:source.index("\n}", start) + 2]

functions = function("void tag_emulation_change_type(") + function("bool tag_emulation_save_data(")

harness = r'''
#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#define NRF_LOG_INFO(...)
#define TAG_MAX_SLOT_NUM 8
typedef enum { TAG_SENSE_NO, TAG_SENSE_LF, TAG_SENSE_HF } tag_sense_type_t;
typedef enum { TAG_TYPE_UNDEFINED = 0, TAG_TYPE_EM410X = 100, TAG_TYPE_MIFARE_1024 = 1001 } tag_specific_type_t;
static struct { uint8_t active_slot; struct { tag_specific_type_t tag_hf, tag_lf; } slots[TAG_MAX_SLOT_NUM]; } slotConfig;
/* One RAM buffer per frequency is shared by all slots; flash keeps a dump per slot. */
static char flash[TAG_MAX_SLOT_NUM][16], ram_hf[16];
static int loads;
static tag_sense_type_t get_sense_type_from_tag_type(tag_specific_type_t type) {
    return type == TAG_TYPE_UNDEFINED ? TAG_SENSE_NO : type < 1000 ? TAG_SENSE_LF : TAG_SENSE_HF;
}
static uint8_t tag_emulation_get_slot(void) { return slotConfig.active_slot; }
static void load_data_by_tag_type(uint8_t slot, tag_specific_type_t type) {
    loads++;
    if (get_sense_type_from_tag_type(type) == TAG_SENSE_HF) memcpy(ram_hf, flash[slot], sizeof(ram_hf));
}
static bool save_data_by_tag_type(uint8_t slot, tag_specific_type_t type) {
    if (get_sense_type_from_tag_type(type) == TAG_SENSE_HF) memcpy(flash[slot], ram_hf, sizeof(ram_hf));
    return true;
}
'''

tests = r'''
int main(void) {
    slotConfig.active_slot = 0;
    slotConfig.slots[0].tag_hf = TAG_TYPE_MIFARE_1024;
    strcpy(flash[0], "active");
    strcpy(flash[3], "other");
    memcpy(ram_hf, flash[0], sizeof(ram_hf));

    tag_emulation_change_type(3, TAG_TYPE_MIFARE_1024);
    assert(slotConfig.slots[3].tag_hf == TAG_TYPE_MIFARE_1024);
    assert(loads == 0 && strcmp(ram_hf, "active") == 0);
    assert(tag_emulation_save_data());
    assert(strcmp(flash[0], "active") == 0 && strcmp(flash[3], "other") == 0);

    strcpy(flash[0], "reloaded");
    tag_emulation_change_type(0, TAG_TYPE_MIFARE_1024);  /* the active slot still reloads */
    assert(loads == 1 && strcmp(ram_hf, "reloaded") == 0);
    puts("Inactive slot type change: PASS");
    return 0;
}
'''

with tempfile.TemporaryDirectory(prefix="chamelab-slot-type-") as directory:
    temp = Path(directory)
    (temp / "test.c").write_text(harness + functions + tests)
    binary = temp / "test"
    subprocess.run(["gcc", "-std=c99", "-O1", "-g", "-Wall", "-Wextra",
                    "-fsanitize=address,undefined", "-fno-sanitize-recover=all",
                    str(temp / "test.c"), "-o", str(binary)], check=True)
    subprocess.run([str(binary)], check=True)
