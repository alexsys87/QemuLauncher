#!/usr/bin/env bash
# Builds the small SD card images used by ZynqSdImageTests (stored gzip'ed next to this script).
# Kernels and ramdisks are dummies: the tests check that the right files are found, not that they boot.
# Needs: dosfstools, mtools, u-boot-tools (mkimage), device-tree-compiler (dtc), fdisk (sfdisk), python3.
# Usage (from the repository root):  bash tests/QemuLauncher.Core.Tests/Fixtures/make-sd-images.sh
set -euo pipefail
out="$(cd "$(dirname "$0")" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cd "$work"
export MTOOLS_SKIP_CHECK=1

# A "zImage": 0x016F2818 at offset 0x24, as in a real self-decompressing ARM kernel.
python3 - <<'EOF'
import struct
data = bytearray(b'\0' * 0x24) + struct.pack('<III', 0x016F2818, 0, 4096)
data += b'KERNEL' * 700
open('zImage', 'wb').write(data)
open('rootfs.cpio.gz', 'wb').write(b'\x1f\x8b' + b'RAMDISK' * 300)
EOF

# Board device tree: console on UART1 (serial0 -> e0001000), 512 MB, FPGA devices in amba_pl.
cat > board-uart1.dts <<'EOF'
/dts-v1/;
/ {
    #address-cells = <1>;
    #size-cells = <1>;
    compatible = "digilent,zynq-zybo", "xlnx,zynq-7000";
    model = "Test board UART1";
    aliases { serial0 = "/amba/serial@e0001000"; };
    chosen {
        bootargs = "console=ttyPS0,115200 earlycon root=/dev/mmcblk0p2 rw rootwait";
        stdout-path = "serial0:115200n8";
    };
    memory@0 { device_type = "memory"; reg = <0x0 0x20000000>; };
    amba {
        #address-cells = <1>;
        #size-cells = <1>;
        serial@e0000000 { compatible = "xlnx,xuartps"; reg = <0xe0000000 0x1000>; };
        serial@e0001000 { compatible = "xlnx,xuartps"; reg = <0xe0001000 0x1000>; };
    };
    amba_pl@0 { compatible = "simple-bus"; };
};
EOF
dtc -q -I dts -O dtb -o board-uart1.dtb board-uart1.dts

# Device tree with the console on UART0 and no bootargs (they come from uEnv.txt).
sed -e 's|/amba/serial@e0001000|/amba/serial@e0000000|' -e '/bootargs/d' -e 's|0x20000000|0x40000000|' -e '/amba_pl/d' \
    board-uart1.dts > board-uart0.dts
dtc -q -I dts -O dtb -o board-uart0.dtb board-uart0.dts

fit_its() {  # $1 = kernel file, $2 = kernel compression, $3 = extra lines of the configuration
cat <<EOF
/dts-v1/;
/ {
    description = "Test FIT";
    #address-cells = <1>;
    images {
        kernel@1 {
            data = /incbin/("$1");
            type = "kernel"; arch = "arm"; os = "linux"; compression = "$2";
            load = <0x8000>; entry = <0x8000>;
        };
        fdt@system-top.dtb {
            data = /incbin/("board-uart1.dtb");
            type = "flat_dt"; arch = "arm"; compression = "none";
        };
        ramdisk@1 {
            data = /incbin/("rootfs.cpio.gz");
            type = "ramdisk"; arch = "arm"; os = "linux"; compression = "none";
        };
    };
    configurations {
        default = "conf@system-top.dtb";
        conf@system-top.dtb { kernel = "kernel@1"; fdt = "fdt@system-top.dtb"; ${3:-} };
    };
};
EOF
}

# 1. PetaLinux-style card, 100 MB (not a power of two): MBR, FAT32 boot partition with BOOT.BIN,
#    boot.scr and image.ub (FIT, data inside the tree), ext4 root partition (left empty here).
fit_its zImage none "" > image.its
mkimage -f image.its image.ub >/dev/null
printf 'echo "Booting from SD"\nfatload mmc 0 0x10000000 image.ub\nbootm 0x10000000\n' > boot.cmd
mkimage -A arm -T script -C none -n boot -d boot.cmd boot.scr >/dev/null
python3 -c "open('BOOT.BIN', 'wb').write(bytes(range(256)) * 16)"
truncate -s 100M petalinux.img
printf 'label: dos\nstart=2048, size=69632, type=c\nstart=71680, type=83\n' | sfdisk -q petalinux.img
truncate -s 34M boot32.fat
mkfs.fat -F 32 -n BOOT boot32.fat >/dev/null
mcopy -i boot32.fat BOOT.BIN boot.scr image.ub ::
dd if=boot32.fat of=petalinux.img bs=512 seek=2048 conv=notrunc status=none

# 2. Classic Xilinx card, 16 MB: MBR with a single FAT16 partition holding BOOT.BIN, uImage,
#    devicetree.dtb, uramdisk.image.gz and uEnv.txt (the root file system is the ramdisk).
mkimage -A arm -O linux -T kernel -C none -a 0x8000 -e 0x8000 -n kernel -d zImage uImage >/dev/null
mkimage -A arm -O linux -T ramdisk -C gzip -n ramdisk -d rootfs.cpio.gz uramdisk.image.gz >/dev/null
cp board-uart0.dtb devicetree.dtb
printf 'bootargs=console=ttyPS0,115200 root=/dev/ram rw earlyprintk\nuenvcmd=fatload mmc 0 0x3000000 uImage\n' > uEnv.txt
truncate -s 16M classic.img
printf 'label: dos\nstart=2048, type=6\n' | sfdisk -q classic.img
truncate -s 15M boot16.fat
mkfs.fat -F 16 -n BOOT boot16.fat >/dev/null
mcopy -i boot16.fat BOOT.BIN uImage devicetree.dtb uramdisk.image.gz uEnv.txt ::
dd if=boot16.fat of=classic.img bs=512 seek=2048 conv=notrunc status=none

# 3. A FAT12 file system without a partition table (2 MB), image.ub with external data
#    (mkimage -E), a gzip'ed kernel and a ramdisk in the configuration.
gzip -9 -n -c zImage > zImage.gz
fit_its zImage.gz gzip 'ramdisk = "ramdisk@1";' > external.its
mkimage -E -f external.its external.ub >/dev/null
truncate -s 2M superfloppy.img
mkfs.fat -F 12 -n BOOT superfloppy.img >/dev/null
mcopy -i superfloppy.img external.ub ::image.ub

for f in petalinux classic superfloppy; do
    gzip -9 -n -c "$f.img" > "$out/$f.img.gz"
done
ls -la "$out"/*.img.gz
