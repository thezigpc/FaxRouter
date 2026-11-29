# Runs a spandsp table generator and captures its stdout into OUT (no shell redirection needed).
separate_arguments(ARG_LIST NATIVE_COMMAND "${ARGS}")
execute_process(COMMAND "${EXE}" ${ARG_LIST} OUTPUT_FILE "${OUT}" RESULT_VARIABLE rc WORKING_DIRECTORY "${WD}")
if(NOT rc EQUAL 0)
  message(FATAL_ERROR "${EXE} ${ARGS} failed: ${rc}")
endif()
