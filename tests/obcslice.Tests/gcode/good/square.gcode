; A 20 mm square at Z 0.2, with only the commands of dialects/klipper-base.json.
; Accepted on k2-plus and on example-bench-fdm with Hyper PLA.
M140 S60
M104 S220 T0
M190 S60
M109 S220
G28
G90
M83
G92 E0
G1 Z0.2 F600
G1 X100 Y100 F6000
G1 X120 Y100 E.8 F1800
G1 X120 Y120 E.8
G1 X100 Y120 E.8
G1 X100 Y100 E.8
g1 x101 y101 ; lower case reads the same
G91
G1 Z5 F600
G1 Z-1
G90
G1 X0 Y0
M106 S255
M107
M104 S0
M140 S0
M400
M84
