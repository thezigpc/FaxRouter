# Builds libspandsp.dll (x64, MSVC) from an untouched freeswitch/spandsp checkout,
# statically linking libtiff and libjpeg-turbo so the result is one self-contained DLL.
cmake_minimum_required(VERSION 3.24)
project(spandsp_win64 C)

set(SPANDSP_ROOT "${CMAKE_CURRENT_LIST_DIR}/../spandsp" CACHE PATH "spandsp checkout")
set(DEPS_PREFIX  "${CMAKE_CURRENT_LIST_DIR}/../out/deps" CACHE PATH "static libtiff/libjpeg install prefix")
set(SRC "${SPANDSP_ROOT}/src")
set(GEN "${CMAKE_CURRENT_BINARY_DIR}/gen")
file(MAKE_DIRECTORY "${GEN}/spandsp")

set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

# ---- spandsp.h from spandsp.h.in (equivalent of what configure would produce for MSVC x64)
set(SPANDSP_USE_FIXED_POINT          "#undef SPANDSP_USE_FIXED_POINT")
set(SPANDSP_MISALIGNED_ACCESS_FAILS  "#undef SPANDSP_MISALIGNED_ACCESS_FAILS")
set(SPANDSP_USE_EXPORT_CAPABILITY    "#define SPANDSP_USE_EXPORT_CAPABILITY 1")
set(SPANDSP_SUPPORT_T43              "#undef SPANDSP_SUPPORT_T43")
set(SPANDSP_SUPPORT_V32BIS           "#undef SPANDSP_SUPPORT_V32BIS")
set(SPANDSP_SUPPORT_V34              "#undef SPANDSP_SUPPORT_V34")
set(SPANDSP_SUPPORT_TIFF_FX          "#undef SPANDSP_SUPPORT_TIFF_FX")
set(SPANDSP_SUPPORT_SSLFAX           "#undef SPANDSP_SUPPORT_SSLFAX")
set(INSERT_INTTYPES_HEADER "#include <inttypes.h>")
set(INSERT_STDINT_HEADER   "#include <stdint.h>")
set(INSERT_MATH_HEADER     "#include <math.h>")
set(INSERT_TGMATH_HEADER   "")
set(INSERT_STDBOOL_HEADER  "#include <stdbool.h>")
configure_file("${SRC}/spandsp.h.in" "${GEN}/spandsp.h" @ONLY)

# config.h for the library build
file(WRITE "${GEN}/config.h" "
#pragma once
#define HAVE_MATH_H 1
#define HAVE_STDBOOL_H 1
#define HAVE_INTTYPES_H 1
#define HAVE_STDINT_H 1
#define HAVE_LIBTIFF 1
#define HAVE_SINF 1
#define HAVE_COSF 1
#define HAVE_TANF 1
#define HAVE_ASINF 1
#define HAVE_ACOSF 1
#define HAVE_ATANF 1
#define HAVE_ATAN2F 1
#define HAVE_CEILF 1
#define HAVE_FLOORF 1
#define HAVE_POWF 1
#define HAVE_EXPF 1
#define HAVE_LOGF 1
#define HAVE_LOG10F 1
#define SPANDSP_USE_EXPORT_CAPABILITY 1
#define PACKAGE \"spandsp\"
#define VERSION \"3.1.1\"
#define _CRT_SECURE_NO_WARNINGS 1
#define strncasecmp _strnicmp
#define strcasecmp _stricmp
#define __inline__ __inline
/* spandsp/unaligned.h sends MSVC down its GCC branch, which selects byte order with
   __BYTE_ORDER__ == __ORDER_BIG_ENDIAN__. MSVC defines neither, so 0 == 0 picks the big-endian
   path and get_net_unaligned_uint32() skips its byte swap: T.4 rows come out shifted 8 px. */
#include <stdlib.h>
#define __ORDER_LITTLE_ENDIAN__ 1234
#define __ORDER_BIG_ENDIAN__ 4321
#define __BYTE_ORDER__ __ORDER_LITTLE_ENDIAN__
#define __builtin_bswap16 _byteswap_ushort
#define __builtin_bswap32 _byteswap_ulong
#define __builtin_bswap64 _byteswap_uint64
")
set(CMAKE_C_STANDARD 17)

set(COMMON_DEFS _CRT_SECURE_NO_WARNINGS _CRT_NONSTDC_NO_DEPRECATE _USE_MATH_DEFINES HAVE_CONFIG_H)
set(COMMON_INC "${GEN}" "${SRC}" "${SRC}/msvc" "${DEPS_PREFIX}/include")

# ---- generator tools -> generated tables
function(spandsp_tool name)
  add_executable(${name} ${ARGN})
  target_include_directories(${name} PRIVATE ${COMMON_INC})
  target_compile_definitions(${name} PRIVATE ${COMMON_DEFS})
endfunction()
spandsp_tool(make_at_dictionary          "${SRC}/make_at_dictionary.c")
spandsp_tool(make_math_fixed_tables      "${SRC}/make_math_fixed_tables.c")
spandsp_tool(make_cielab_luts            "${SRC}/make_cielab_luts.c")
spandsp_tool(make_t43_gray_code_tables   "${SRC}/make_t43_gray_code_tables.c")
spandsp_tool(make_modem_filter           "${SRC}/make_modem_filter.c" "${SRC}/filter_tools.c" "${SRC}/msvc/getopt.c")
spandsp_tool(make_modem_godard_descriptor "${SRC}/make_modem_godard_descriptor.c" "${SRC}/filter_tools.c")

set(GENERATED)
function(gen out tool)
  string(JOIN " " ARGN ${ARGN})
  add_custom_command(OUTPUT "${GEN}/${out}"
    COMMAND ${CMAKE_COMMAND} "-DEXE=$<TARGET_FILE:${tool}>" "-DARGS=${ARGN}" "-DOUT=${GEN}/${out}"
            "-DWD=${GEN}" -P "${CMAKE_CURRENT_LIST_DIR}/run_gen.cmake"
    DEPENDS ${tool} "${CMAKE_CURRENT_LIST_DIR}/run_gen.cmake" VERBATIM)
  set(GENERATED ${GENERATED} "${GEN}/${out}" PARENT_SCOPE)
endfunction()
gen(at_interpreter_dictionary.h make_at_dictionary)
gen(math_fixed_tables.h         make_math_fixed_tables)
gen(cielab_luts.h               make_cielab_luts)
gen(t43_gray_code_tables.h      make_t43_gray_code_tables)
gen(v17_v32bis_rx_rrc.h         make_modem_filter -m V.17 -r)
gen(v17_v32bis_tx_rrc.h         make_modem_filter -m V.17 -t)
gen(v17_v32bis_rx_godard.h      make_modem_godard_descriptor 1800.0 2400.0 0.99 1000.0 100.0 15 1)
gen(v22bis_rx_1200_rrc.h        make_modem_filter -m V.22bis1200 -r)
gen(v22bis_rx_2400_rrc.h        make_modem_filter -m V.22bis2400 -r)
gen(v22bis_tx_rrc.h             make_modem_filter -m V.22bis -t)
gen(v27ter_rx_2400_rrc.h        make_modem_filter -m V.27ter2400 -r)
gen(v27ter_rx_4800_rrc.h        make_modem_filter -m V.27ter4800 -r)
gen(v27ter_tx_2400_rrc.h        make_modem_filter -m V.27ter2400 -t)
gen(v27ter_tx_4800_rrc.h        make_modem_filter -m V.27ter4800 -t)
gen(v29rx_rrc.h                 make_modem_filter -m V.29 -r)
gen(v29rx_godard.h              make_modem_godard_descriptor 1700.0 2400.0 0.99 1000.0 30.0 5 1)
gen(v29tx_rrc.h                 make_modem_filter -m V.29 -t)

# ---- the library (source list from src/Makefile.am, without V.32bis, V.34, SSL fax)
set(LIB_SOURCES ademco_contactid adsi agc_float alloc async at_interpreter awgn bell_r2_mf bert
  bit_operations bitstream complex_filters complex_vector_float complex_vector_int crc data_modems
  dds_float dds_int dtmf echo fax fax_modems fsk g711 g722 g726 godard gsm0610_decode gsm0610_encode
  gsm0610_long_term gsm0610_lpc gsm0610_preprocess gsm0610_rpe gsm0610_short_term hdlc ima_adpcm
  image_translate logging lpc10_analyse lpc10_decode lpc10_encode lpc10_placev lpc10_voicing math_fixed
  modem_echo modem_connect_tones noise oki_adpcm playout plc power_meter queue schedule sig_tone
  silence_gen sprt super_tone_rx super_tone_tx swept_tone t30 t30_api t30_logging t31 t35 t38_core
  t38_gateway t38_non_ecm_buffer t38_terminal t4_t6_decode t4_t6_encode t4_rx t4_tx t42 t43
  t81_t82_arith_coding t85_decode t85_encode testcpuid time_scale timezone tone_detect tone_generate
  v150_1 v150_1_sse v17rx v17tx v18 v22bis_rx v22bis_tx v27ter_rx v27ter_tx v29rx v29tx v42 v42bis
  v8 v80 vector_float vector_int)
list(TRANSFORM LIB_SOURCES PREPEND "${SRC}/")
list(TRANSFORM LIB_SOURCES APPEND ".c")
list(APPEND LIB_SOURCES "${SRC}/msvc/gettimeofday.c")

add_library(spandsp SHARED ${LIB_SOURCES} ${GENERATED})
set_target_properties(spandsp PROPERTIES OUTPUT_NAME libspandsp)
target_include_directories(spandsp PRIVATE ${COMMON_INC})
target_compile_definitions(spandsp PRIVATE ${COMMON_DEFS} LIBSPANDSP_EXPORTS _USRDLL)
target_compile_options(spandsp PRIVATE /W1 /wd4244 /wd4267 /wd4305)
find_library(TIFF_LIB NAMES tiff PATHS "${DEPS_PREFIX}/lib" NO_DEFAULT_PATH REQUIRED)
find_library(JPEG_LIB NAMES jpeg-static jpeg PATHS "${DEPS_PREFIX}/lib" NO_DEFAULT_PATH REQUIRED)
target_link_libraries(spandsp PRIVATE ${TIFF_LIB} ${JPEG_LIB} ws2_32)
install(TARGETS spandsp RUNTIME DESTINATION bin ARCHIVE DESTINATION lib)
