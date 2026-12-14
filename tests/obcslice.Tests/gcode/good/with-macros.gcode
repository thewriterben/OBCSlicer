; The same idea with a start and an end macro (dialect-test-macros.json).
; After a macro the file says G90 again before it moves: the macro's body is on the printer.
START_PRINT EXTRUDER_TEMP=220 BED_TEMP=60
SET_NOTE MSG=first_layer COUNT=1
G90
G1 X10 Y10 Z0.2 F6000
G1 X340 Y10 E5
G1 X350 Y350 Z350
END_PRINT
