#!/usr/bin/env bash
# Builds the small SD card images used by ZynqSdImageTests (stored gzip'ed next to this script).
# Kernels and ramdisks are dummies: the tests check that the right files are found, not that they boot.
# Needs: dosfstools, mtools, u-boot-tools (mkimage), device-tree-compiler (dtc), fdisk (sfdisk), python3,
# and bootgen (https://github.com/Xilinx/bootgen, "make"; set BOOTGEN to its path) for uboot.img.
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

# 4. Like alpine_linux_manual's Antminer S9 card: FAT32 at 4 MiB with zImage, devicetree.dtb, uInitrd
#    (U-Boot ramdisk header), boot.scr that sets bootargs with ${bootargs_extra} and a uEnv.txt that only
#    sources it; two Linux partitions. The device tree has the Ethernet PHY at MDIO address 1.
cat > s9.dts <<'DTS'
/dts-v1/;
/ {
    #address-cells = <1>;
    #size-cells = <1>;
    compatible = "bitmain,antminer-s9", "xlnx,zynq-7000";
    model = "Test S9";
    aliases { ethernet0 = &gem0; serial0 = &uart1; };
    chosen { bootargs = "earlycon"; stdout-path = "serial0:115200n8"; };
    memory@0 { device_type = "memory"; reg = <0x0 0x20000000>; };
    axi {
        #address-cells = <1>;
        #size-cells = <1>;
        uart0: serial@e0000000 { compatible = "xlnx,xuartps"; reg = <0xe0000000 0x1000>; status = "disabled"; };
        uart1: serial@e0001000 { compatible = "xlnx,xuartps"; reg = <0xe0001000 0x1000>; };
        gem0: ethernet@e000b000 {
            compatible = "cdns,zynq-gem"; reg = <0xe000b000 0x1000>;
            #address-cells = <1>; #size-cells = <0>;
            phy-mode = "rgmii-id"; phy-handle = <&ethernet_phy>;
            ethernet_phy: ethernet-phy@1 { reg = <1>; };
        };
    };
};
DTS
dtc -q -I dts -O dtb -o s9.dtb s9.dts
mkimage -A arm -O linux -T ramdisk -C gzip -d rootfs.cpio.gz uInitrd >/dev/null
cat > s9.cmd <<'CMD'
echo Booting Alpine
setenv kernel_addr_r 0x2000000
if test -z "${devtype}"; then setenv devtype mmc; setenv devnum 0; setenv distro_bootpart 1; fi
setenv bootargs console=ttyPS0,115200 earlycon ${bootargs_extra}
if load ${devtype} ${devnum}:${distro_bootpart} ${kernel_addr_r} zImage && load ${devtype} ${devnum}:${distro_bootpart} 0x4000000 devicetree.dtb && load ${devtype} ${devnum}:${distro_bootpart} 0x5000000 uInitrd; then bootz ${kernel_addr_r} 0x5000000 0x4000000; fi
CMD
mkimage -A arm -O linux -T script -C none -n boot -d s9.cmd s9.scr >/dev/null
printf '%s\n' 'uenvcmd=load mmc 0:1 0x3000000 boot.scr && source 0x3000000' > s9-uEnv.txt
truncate -s 34M s9boot.fat
mkfs.fat -F 32 -n BOOT s9boot.fat >/dev/null
mcopy -i s9boot.fat BOOT.BIN zImage uInitrd ::
mcopy -i s9boot.fat s9.dtb ::devicetree.dtb
mcopy -i s9boot.fat s9.scr ::boot.scr
mcopy -i s9boot.fat s9-uEnv.txt ::uEnv.txt
truncate -s 43M s9.img
printf 'label: dos\nunit: sectors\nstart=8192, size=69632, type=c, bootable\nstart=77824, size=4096, type=83\nstart=81920, size=4096, type=83\n' | sfdisk -q s9.img
dd if=s9boot.fat of=s9.img bs=1M seek=4 conv=notrunc status=none

# 5. Not Zynq: a Raspberry Pi 2 boot partition (firmware, kernel7.img, bcm2709 dtb, config.txt,
#    cmdline.txt) and a BeagleBone card with a zImage and its device tree. Both FAT12 without partitions.
other_dtb() {  # $1 = output, $2 = model, $3 = compatible
    printf '/dts-v1/;\n/ { #address-cells = <1>; #size-cells = <1>; model = "%s"; compatible = %s;\n  memory@0 { device_type = "memory"; reg = <0x0 0x20000000>; }; };\n' "$2" "$3" \
        | dtc -q -I dts -O dtb -o "$1" -
}
other_dtb bcm2709-rpi-2-b.dtb "Raspberry Pi 2 Model B" '"raspberrypi,2-model-b", "brcm,bcm2836"'
other_dtb am335x-boneblack.dtb "TI AM335x BeagleBone Black" '"ti,am335x-bone-black", "ti,am33xx"'
head -c 512 /dev/zero > bootcode.bin; head -c 512 /dev/zero > start.elf
printf 'arm_64bit=0\n' > config.txt
printf 'console=serial0,115200 console=tty1 root=PARTUUID=12345678-02 rootfstype=ext4 rootwait\n' > cmdline.txt
cp zImage kernel7.img
truncate -s 2M raspberrypi.img
mkfs.fat -F 12 -n BOOT raspberrypi.img >/dev/null
mcopy -i raspberrypi.img bootcode.bin start.elf config.txt cmdline.txt kernel7.img bcm2709-rpi-2-b.dtb ::
truncate -s 2M beaglebone.img
mkfs.fat -F 12 -n BOOT beaglebone.img >/dev/null
mcopy -i beaglebone.img zImage am335x-boneblack.dtb ::

# 6. A card like those made with mkimage -f or Yocto: FAT32 with fit.itb (a kernel and two device trees; the
#    default configuration has the console on UART0) and a boot.scr that boots the second configuration by
#    name (bootm ${loadaddr}#${fit_config}), whose device tree has the console on UART1; a Linux partition.
cat > fit-itb.its <<'ITS'
/dts-v1/;
/ {
    description = "Zynq FIT";
    #address-cells = <1>;
    images {
        kernel-1 {
            data = /incbin/("zImage");
            type = "kernel"; arch = "arm"; os = "linux"; compression = "none";
            load = <0x8000>; entry = <0x8000>;
            hash-1 { algo = "sha256"; };
        };
        fdt-uart0 {
            data = /incbin/("board-uart0.dtb");
            type = "flat_dt"; arch = "arm"; compression = "none";
        };
        fdt-uart1 {
            data = /incbin/("board-uart1.dtb");
            type = "flat_dt"; arch = "arm"; compression = "none";
        };
    };
    configurations {
        default = "conf-1";
        conf-1 { kernel = "kernel-1"; fdt = "fdt-uart0"; };
        conf-2 { kernel = "kernel-1"; fdt = "fdt-uart1"; };
    };
};
ITS
mkimage -f fit-itb.its fit.itb >/dev/null
cat > fit-itb.cmd <<'CMD'
setenv loadaddr 0x10000000
setenv fit_config conf-2
fatload mmc 0 ${loadaddr} fit.itb
bootm ${loadaddr}#${fit_config}
CMD
mkimage -A arm -O linux -T script -C none -n boot -d fit-itb.cmd fit-itb.scr >/dev/null
truncate -s 33M itbboot.fat
mkfs.fat -F 32 -n BOOT itbboot.fat >/dev/null
mcopy -i itbboot.fat BOOT.BIN fit.itb ::
mcopy -i itbboot.fat fit-itb.scr ::boot.scr
truncate -s 64M fit-itb.img
printf 'label: dos\nstart=2048, size=67584, type=c\nstart=69632, type=83\n' | sfdisk -q fit-itb.img
dd if=itbboot.fat of=fit-itb.img bs=512 seek=2048 conv=notrunc status=none

# 8. U-Boot boot: a real BOOT.BIN made by bootgen (PetaLinux 2020+ layout: FSBL, bitstream, U-Boot,
#    system.dtb as a data partition at 0x100000). The FAT has no kernel and no device tree: boot.scr
#    loads the kernel from /boot of the Linux partition, so only booting through U-Boot can start it.
python3 - <<'EOF'
import struct
def elf(path, vaddr, payload):
    eh = b'\x7fELF' + bytes([1, 1, 1, 0]) + bytes(8)
    eh += struct.pack('<HHIIIIIHHHHHH', 2, 40, 1, vaddr, 52, 0, 0x5000000, 52, 32, 1, 40, 0, 0)
    ph = struct.pack('<IIIIIIII', 1, 0x1000, vaddr, vaddr, len(payload), len(payload), 5, 0x1000)
    data = eh + ph
    open(path, 'wb').write(data + bytes(0x1000 - len(data)) + payload)
elf('fsbl.elf', 0x0, b'FSBL' + bytes(252))
uboot = b'\xfe\xff\xff\xea' + b'U-Boot 2024.01 (QemuLauncher fixture)\0'
elf('u-boot.elf', 0x4000000, uboot + bytes((-len(uboot)) % 4) + bytes(range(256)) * 16)
def field(tag, text):
    b = text.encode() + b'\0'
    return tag + struct.pack('>H', len(b)) + b
bits = b'\xff' * 32 + bytes.fromhex('000000bb11220044ffffffffffffffffaa995566') + bytes(44)
bit = bytes.fromhex('00090ff00ff00ff00ff0000001') + field(b'a', 'system_wrapper;UserID=0XFFFFFFFF') \
    + field(b'b', '7z010clg400') + field(b'c', '2026/12/08') + field(b'd', '12:00:00') + b'e' + struct.pack('>I', len(bits)) + bits
open('system.bit', 'wb').write(bit)
EOF
cp board-uart1.dtb system.dtb
cat > uboot.bif <<'BIF'
the_ROM_image:
{
	[bootloader] fsbl.elf
	system.bit
	u-boot.elf
	[load=0x100000] system.dtb
}
BIF
"${BOOTGEN:-bootgen}" -arch zynq -image uboot.bif -o uboot-BOOT.BIN -w on >/dev/null
cat > uboot.cmd <<'CMD'
load mmc 0:2 0x8000 /boot/zImage
bootz 0x8000 - 0x100000
CMD
mkimage -A arm -O linux -T script -C none -n boot -d uboot.cmd uboot.scr >/dev/null
truncate -s 33M ubootboot.fat
mkfs.fat -F 32 -n BOOT ubootboot.fat >/dev/null
mcopy -i ubootboot.fat uboot-BOOT.BIN ::BOOT.BIN
mcopy -i ubootboot.fat uboot.scr ::boot.scr
truncate -s 64M uboot.img
printf 'label: dos\nstart=2048, size=67584, type=c\nstart=69632, type=83\n' | sfdisk -q uboot.img
dd if=ubootboot.fat of=uboot.img bs=512 seek=2048 conv=notrunc status=none

# 9. U-Boot's SPL as BOOT.BIN (mkimage -T zynqimage), as in the Antminer S9 Alpine images: U-Boot proper
#    is u-boot.img next to it (legacy image, type firmware: U-Boot with its device tree appended), the
#    kernel is in fit.itb. spl-fit: the same with U-Boot proper as a FIT (SPL_LOAD_FIT, mkimage -f auto -E,
#    device tree as a separate image) under a name of its own (uboot-s9.bin: found by its header), on a
#    FAT12 card without partitions.
python3 - <<'EOF'
spl = b'\xfe\xff\xff\xea' + b'U-Boot SPL 2026.10 (QemuLauncher fixture)\0'
open('spl.bin', 'wb').write(spl + bytes((-len(spl)) % 4) + bytes(range(256)) * 4)
code = b'\xfe\xff\xff\xea' + b'U-Boot 2026.10 (QemuLauncher fixture)\0'
open('u-boot-nodtb.bin', 'wb').write(code + bytes((-len(code)) % 8) + bytes(range(256)) * 8)
EOF
mkimage -T zynqimage -d spl.bin spl-BOOT.BIN >/dev/null
cat u-boot-nodtb.bin s9.dtb > u-boot-dtb.bin
mkimage -A arm -T firmware -C none -O u-boot -a 0x4000000 -e 0x4000000 -n "U-Boot 2026.10" -d u-boot-dtb.bin u-boot.img >/dev/null
mkimage -f auto -A arm -T firmware -C none -O u-boot -a 0x4000000 -e 0x4000000 -E -n "U-Boot 2026.10" \
    -b s9.dtb -d u-boot-nodtb.bin u-boot.itb >/dev/null
cat > spl-fit.its <<'ITS'
/dts-v1/;
/ {
    description = "S9 FIT";
    #address-cells = <1>;
    images {
        kernel { data = /incbin/("zImage"); type = "kernel"; arch = "arm"; os = "linux"; compression = "none"; load = <0x8000>; entry = <0x8000>; };
        fdt { data = /incbin/("s9.dtb"); type = "flat_dt"; arch = "arm"; compression = "none"; };
    };
    configurations { default = "conf"; conf { kernel = "kernel"; fdt = "fdt"; }; };
};
ITS
mkimage -f spl-fit.its s9-fit.itb >/dev/null
printf '%s\n' 'load mmc 0:1 0x10000000 fit.itb && load mmc 0:1 0x5000000 uInitrd && bootm 0x10000000 0x5000000' > spl.cmd
mkimage -A arm -O linux -T script -C none -n boot -d spl.cmd spl.scr >/dev/null
truncate -s 33M splboot.fat
mkfs.fat -F 32 -n BOOT splboot.fat >/dev/null
mcopy -i splboot.fat spl-BOOT.BIN ::BOOT.BIN
mcopy -i splboot.fat u-boot.img uInitrd ::
mcopy -i splboot.fat s9-fit.itb ::fit.itb
mcopy -i splboot.fat spl.scr ::boot.scr
truncate -s 64M spl.img
printf 'label: dos\nstart=2048, size=67584, type=c\nstart=69632, type=83\n' | sfdisk -q spl.img
dd if=splboot.fat of=spl.img bs=512 seek=2048 conv=notrunc status=none
truncate -s 2M spl-fit.img
mkfs.fat -F 12 -n BOOT spl-fit.img >/dev/null
mcopy -i spl-fit.img spl-BOOT.BIN ::BOOT.BIN
mcopy -i spl-fit.img u-boot.itb ::uboot-s9.bin
mcopy -i spl-fit.img spl.scr ::boot.scr
mcopy -i spl-fit.img s9.dtb ::devicetree.dtb

for f in petalinux classic superfloppy s9 raspberrypi beaglebone fit-itb uboot spl spl-fit; do
    gzip -9 -n -c "$f.img" > "$out/$f.img.gz"
done
ls -la "$out"/*.img.gz
