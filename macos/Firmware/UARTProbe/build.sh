#!/bin/sh
set -eu
cd "$(dirname "$0")"
project=${1:-/Users/liujiale/personalprojoct/lanqiaocup/examplestudy}
mkdir -p build
arm-none-eabi-gcc -mcpu=cortex-m4 -mthumb -Os -Wall -Wextra -Werror -nostdlib \
  -I"$project/Drivers/CMSIS/Device/ST/STM32G4xx/Include" \
  -I"$project/Drivers/CMSIS/Include" -Wl,-Ttext=0x20003000,-e,probe_entry \
  main.c -o build/uart-probe.elf
arm-none-eabi-objcopy -O binary build/uart-probe.elf build/uart-probe.bin
arm-none-eabi-nm build/uart-probe.elf | grep ' probe_entry$'
