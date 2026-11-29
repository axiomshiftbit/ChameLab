"""Fill the real MIFARE Classic auth log past its capacity under ASan/UBSan."""
from pathlib import Path
import re
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1] / "application/src/rfid/nfctag/hf"
source = (root / "nfc_mf1.c").read_text()
header = (root / "nfc_mf1.h").read_text()

log_type = re.search(r"typedef struct \{[^}]*\} PACKED nfc_tag_mf1_auth_log_t;", header).group(0)
log_size = re.search(r"#define MF1_AUTH_LOG_MAX_SIZE\s+(\d+)", source).group(1)
uid_macro = re.search(r"#define UID_BY_CASCADE_LEVEL .*", source).group(0)
start = source.index("void append_mf1_auth_log_step1(")
end = source.index("\n}", source.index("void append_mf1_auth_log_step3(")) + 2
functions = source[start:end]

harness = r'''
#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#define PACKED __attribute__((packed))
#define NRF_LOG_INFO(...)
#define NFC_TAG_14A_UID_SINGLE_SIZE 4
''' + log_type + f"\n#define MF1_AUTH_LOG_MAX_SIZE {log_size}\n" + r'''
/* The log is followed by other state in RAM; a heap block makes ASan catch a write past it. */
struct nfc_tag_mf1_auth_log_buffer { uint32_t count; nfc_tag_mf1_auth_log_t logs[MF1_AUTH_LOG_MAX_SIZE]; };
static struct nfc_tag_mf1_auth_log_buffer *log_buffer;
#define m_auth_log (*log_buffer)
static uint8_t uid_size = 4, uid[10] = {1, 2, 3, 4};
static struct { uint8_t *size, *uid; } m_shadow_coll_res = {&uid_size, uid};
static struct { struct { bool detection_enable; } config; } information = {{true}}, *m_tag_information = &information;
''' + uid_macro + "\n"

tests = r'''
static void authenticate(uint32_t n) {
    uint8_t nonce[4], nr[4] = {0}, ar[4] = {0};
    memcpy(nonce, &n, 4);
    append_mf1_auth_log_step1(n & 1, false, (uint8_t)n, nonce);
    append_mf1_auth_log_step2(nr, ar);
    append_mf1_auth_log_step3(true);
}

int main(void) {
    log_buffer = malloc(sizeof(*log_buffer));
    assert(log_buffer);
    log_buffer->count = 0xFFFFFFFF;  /* noinit RAM after a cold reset */
    for (uint32_t n = 0; n < MF1_AUTH_LOG_MAX_SIZE + 5; n++) authenticate(n);
    assert(log_buffer->count == MF1_AUTH_LOG_MAX_SIZE);
    uint32_t last;
    memcpy(&last, log_buffer->logs[MF1_AUTH_LOG_MAX_SIZE - 1].nt, 4);
    assert(last == MF1_AUTH_LOG_MAX_SIZE - 1);  /* later attempts do not overwrite the last record */
    free(log_buffer);
    puts("MIFARE Classic auth log bounds: PASS");
    return 0;
}
'''

with tempfile.TemporaryDirectory(prefix="chamelab-mf1-auth-log-") as directory:
    temp = Path(directory)
    (temp / "test.c").write_text(harness + functions + tests)
    binary = temp / "test"
    subprocess.run(["gcc", "-std=c99", "-O1", "-g", "-Wall", "-Wextra", "-Wno-unused-parameter",
                    "-fsanitize=address,undefined", "-fno-sanitize-recover=all",
                    str(temp / "test.c"), "-o", str(binary)], check=True)
    subprocess.run([str(binary)], check=True)
