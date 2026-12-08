using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using QemuLauncher.Core.Machines;

namespace QemuLauncher.Core.Boards;

/// <summary>A boot file taken from the SD card image.</summary>
/// <param name="FileName">Name it is written under in the VM folder.</param>
/// <param name="Source">Where it came from, for the user: "zImage", "image.ub: kernel@1".</param>
public sealed record BootFile(string FileName, byte[] Data, string Source);

/// <summary>Paths of the boot files written into the VM folder (<see cref="ZynqSdImage.WriteBootFiles"/>).</summary>
/// <param name="Kernel">Null when the card has no kernel the program can find (U-Boot loads it).</param>
/// <param name="UBoot">U-Boot taken from BOOT.BIN (raw, for QEMU's loader), or null.</param>
/// <param name="UBootFiles">The other partitions of BOOT.BIN the FSBL loads (<see cref="ZynqSdImage.UBootFiles"/>), written next to it.</param>
public sealed record SdBootFiles(string? Kernel, string DeviceTree, string? Ramdisk, string? UBoot, IReadOnlyList<VmMemoryFile>? UBootFiles = null);

/// <summary>Why an SD card image cannot be started.</summary>
public enum SdImageError
{
    /// <summary>The file has neither a partition table nor a FAT file system.</summary>
    NoPartitions,

    /// <summary>No partition holds a readable FAT file system (the boot partition).</summary>
    NoBootPartition,

    /// <summary>No zImage/uImage/Image, no image.ub with a kernel, and no U-Boot in BOOT.BIN to load one.</summary>
    NoKernel,

    /// <summary>No .dtb and no device tree in image.ub; Zynq Linux cannot start without one.</summary>
    NoDeviceTree,

    /// <summary>The FIT image (image.ub) uses a compression other than none or gzip.</summary>
    UnsupportedCompression,

    /// <summary>The image is for Zynq UltraScale+ (64-bit ARM), not Zynq-7000.</summary>
    NotZynq7000,

    /// <summary>
    /// The image is for another board (Raspberry Pi, BeagleBone…): its device tree is not Zynq-7000, or the
    /// boot partition holds another board's firmware. Detail: the board's name.
    /// </summary>
    OtherBoard,
}

/// <summary>What the user should know about a started image.</summary>
public enum SdImageNote
{
    /// <summary>BOOT.BIN (FSBL, bitstream, U-Boot) is not used: QEMU starts Linux directly.</summary>
    BootBinIgnored,

    /// <summary>BOOT.BIN is encrypted (AES key in eFUSE/BBRAM): its U-Boot cannot be used.</summary>
    BootBinEncrypted,

    /// <summary>The device tree describes FPGA (PL) devices, which QEMU does not emulate.</summary>
    ProgrammableLogic,

    /// <summary>The console UART is unknown: both UARTs are shown in the QEMU window.</summary>
    ConsoleUnknown,

    /// <summary>The card is not a power of two in size: the VM's copy-on-write disk is larger.</summary>
    CardEnlarged,

    /// <summary>The device tree is not for Zynq-7000.</summary>
    NotZynqDeviceTree,

    /// <summary>
    /// The Ethernet PHY was moved to MDIO address 7 in the VM's copy of the device tree: QEMU's GEM model
    /// answers only there, and at another address eth0 never comes up.
    /// </summary>
    PhyAddressMoved,
}

/// <summary>Where the kernel command line came from.</summary>
public enum BootArgumentsSource
{
    BootScript,
    UEnv,
    DeviceTree,
    Default,
}

/// <summary>
/// Reads an SD card image of a Zynq-7000 board (Zynq-7010/7020) and prepares it for QEMU. QEMU has no
/// BootROM, so BOOT.BIN is not run as a whole. Either the kernel, device tree and ramdisk are taken from
/// the FAT boot partition (separate files or a FIT image such as image.ub) and started with
/// -kernel/-dtb/-initrd, or U-Boot is taken out of BOOT.BIN (<see cref="UBoot"/>) and started instead of
/// the FSBL, and boots the card as on the board. The card itself is attached as the SD card.
/// </summary>
public sealed partial class ZynqSdImage
{
    /// <summary>Linux names the Zynq UARTs ttyPS*, and QEMU's first -serial is UART0 (0xE0000000).</summary>
    public const string DefaultConsole = "console=ttyPS0,115200";

    private static readonly string[] RaspberryPiFiles = ["bootcode.bin", "start.elf", "start4.elf", "fixup.dat", "config.txt", "cmdline.txt", "kernel7.img", "kernel8.img", "kernel7l.img"];

    /// <summary>Devices only Zynq-7000 has (the Zynq UltraScale+ ones were rejected before).</summary>
    private static bool IsZynqDevice(string compatible) =>
        compatible.StartsWith("xlnx,zynq-", StringComparison.OrdinalIgnoreCase) || compatible.StartsWith("xlnx,ps7-", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] KernelNames = ["zImage", "uImage", "Image", "vmlinuz"];

    /// <summary>U-Boot proper next to U-Boot's SPL (BOOT.BIN): the names the SPL loads it by.</summary>
    private static readonly string[] UBootProperNames = ["u-boot.img", "u-boot.itb", "u-boot-dtb.img"];
    private static readonly string[] DeviceTreeNames = ["devicetree.dtb", "system.dtb", "system-top.dtb"];
    private static readonly string[] RamdiskNames = ["uramdisk.image.gz", "rootfs.cpio.gz.u-boot", "rootfs.cpio.gz", "ramdisk.image.gz", "uInitrd", "initrd.img"];
    private static readonly string[] FitNames = ["image.ub", "image.itb", "fit.itb", "fitImage", "fitImage.itb", "kernel.itb", "linux.itb", "boot.itb"];

    /// <summary>Extensions of FIT images: "image.ub" (PetaLinux), "fit.itb" (mkimage -f), "*.fit".</summary>
    private static readonly string[] FitExtensions = [".ub", ".itb", ".fit"];
    private static readonly string[] ScriptNames = ["boot.scr", "boot.cmd", "uboot.scr"];

    /// <summary>BOOT.BIN holds the FSBL, the bitstream (a few MB) and U-Boot; larger files are not read.</summary>
    private const long MaxBootBinSize = 64L << 20;

    private ZynqSdImage(string imagePath, long imageSize, IReadOnlyList<DiskPartition> partitions)
    {
        ImagePath = imagePath;
        ImageSize = imageSize;
        Partitions = partitions;
    }

    public string ImagePath { get; }

    public long ImageSize { get; }

    public IReadOnlyList<DiskPartition> Partitions { get; }

    /// <summary>Set when the image cannot be started; the other properties may then be incomplete.</summary>
    public SdImageError? Error { get; private set; }

    /// <summary>Detail of <see cref="Error"/> (e.g. the compression name).</summary>
    public string? ErrorDetail { get; private set; }

    public BootFile? Kernel { get; private set; }

    /// <summary>
    /// The device tree for QEMU's xilinx-zynq-a9: the card's one, with the Ethernet PHY moved to
    /// <see cref="QemuGemPhyAddress"/> when it is elsewhere (<see cref="SdImageNote.PhyAddressMoved"/>).
    /// </summary>
    public BootFile? DeviceTreeFile { get; private set; }

    /// <summary>
    /// The device tree as it is on the card. AMD/Xilinx's arm-generic-fdt-7series takes the PHY address
    /// from it, so it needs no change.
    /// </summary>
    public BootFile? OriginalDeviceTree { get; private set; }

    /// <summary>CPU cores the device tree describes (/cpus/cpu@N); null when it does not say.</summary>
    public int? CpuCount { get; private set; }

    public BootFile? Ramdisk { get; private set; }

    /// <summary>
    /// The image the FSBL in BOOT.BIN hands off to, normally U-Boot, with its load and entry addresses;
    /// or, when BOOT.BIN is U-Boot's own SPL, U-Boot proper from u-boot.img on the card
    /// (<see cref="UBootAfterSpl"/>). Null when there is neither.
    /// </summary>
    public LoadableImage? UBoot { get; private set; }

    /// <summary>
    /// <see cref="UBoot"/> is u-boot.img from the card, which U-Boot's SPL (BOOT.BIN) loads on the board.
    /// QEMU starts it in place of the SPL, which needs the DDR controller QEMU does not have.
    /// </summary>
    public bool UBootAfterSpl { get; private set; }

    /// <summary>
    /// What the FSBL loads besides <see cref="UBoot"/> (system.dtb at 0x100000...), put into memory before
    /// U-Boot starts.
    /// </summary>
    public IReadOnlyList<LoadableImage> UBootFiles { get; private set; } = [];

    /// <summary>The kernel can be started directly (-kernel); otherwise only U-Boot can boot the card.</summary>
    public bool CanBootKernel => Kernel is not null;

    public string BootArguments { get; private set; } = DefaultConsole;

    public BootArgumentsSource BootArgumentsFrom { get; private set; } = BootArgumentsSource.Default;

    /// <summary>0 or 1: the UART the Linux console is on; null when the device tree does not say.</summary>
    public int? ConsoleUart { get; private set; }

    /// <summary>Memory size from the device tree's /memory node, if it is plausible for a Zynq board.</summary>
    public int? MemoryMb { get; private set; }

    public List<SdImageNote> Notes { get; } = [];

    /// <summary>Size QEMU accepts for the SD card: the image size rounded up to a power of two.</summary>
    public long SdCardSize => (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)Math.Max(ImageSize, 512));

    /// <summary>
    /// The serial port of the console: QEMU's first -serial is UART0, the second UART1. When the device tree
    /// does not tell, UART1: most boards (Zybo, ZedBoard, MicroZed, Antminer S9…) have the console there.
    /// </summary>
    public int ConsoleSerialPort => ConsoleUart ?? 1;

    /// <summary>
    /// MDIO address of the PHY that QEMU's Zynq GEM model emulates (hw/arm/xilinx_zynq.c sets
    /// "phy-addr" to 7 itself, so -global cannot change it).
    /// </summary>
    public const uint QemuGemPhyAddress = 7;

    /// <summary>Reads the image; never throws for a bad image (see <see cref="Error"/>), only for I/O errors.</summary>
    public static ZynqSdImage Analyze(string imagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        using var disk = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        return Analyze(disk, imagePath);
    }

    public static ZynqSdImage Analyze(Stream disk, string imagePath)
    {
        ArgumentNullException.ThrowIfNull(disk);
        var partitions = PartitionTable.Read(disk);
        var result = new ZynqSdImage(imagePath, disk.Length, partitions);
        if (partitions.Count == 0)
        {
            return result.Fail(SdImageError.NoPartitions);
        }

        FatVolume? boot = null;
        foreach (var partition in partitions.OrderBy(p => p.Kind == PartitionKind.Fat ? 0 : 1))
        {
            if (partition.Kind != PartitionKind.Linux && FatVolume.TryOpen(disk, partition.Offset) is { } volume)
            {
                boot = volume;
                break;
            }
        }

        if (boot is null)
        {
            return result.Fail(SdImageError.NoBootPartition);
        }

        result.ReadBootPartition(boot);
        if (result.Error is null && result.SdCardSize != result.ImageSize)
        {
            result.Notes.Add(SdImageNote.CardEnlarged);
        }

        return result;
    }

    /// <summary>
    /// Writes the kernel, device tree and ramdisk into <paramref name="folder"/>. <paramref name="movePhy"/>:
    /// the device tree with the PHY at QEMU's address (xilinx-zynq-a9), else the card's own one.
    /// </summary>
    public SdBootFiles WriteBootFiles(string folder, bool movePhy = true)
    {
        if (Error is not null || DeviceTreeFile is null || (Kernel is null && UBoot is null))
        {
            throw new InvalidOperationException("The image cannot be started.");
        }

        Directory.CreateDirectory(folder);
        string Write(BootFile file)
        {
            var path = Path.Combine(folder, file.FileName);
            File.WriteAllBytes(path, file.Data);
            return path;
        }

        return new SdBootFiles(
            Kernel is null ? null : Write(Kernel),
            Write(movePhy ? DeviceTreeFile : OriginalDeviceTree ?? DeviceTreeFile),
            Ramdisk is null ? null : Write(Ramdisk),
            UBoot is null ? null : Write(new BootFile(UBootFileName, UBoot.Data, UBoot.Name ?? "BOOT.BIN")),
            UBoot is null ? [] : UBootFiles.Select((f, i) => new VmMemoryFile
            {
                Path = Write(new BootFile(FormattableString.Invariant($"fsbl-load-{i + 1}-{f.LoadAddress:x8}.bin"), f.Data, "BOOT.BIN")),
                Address = f.LoadAddress,
            }).ToList());
    }

    /// <summary>File name of U-Boot (raw, taken out of BOOT.BIN) in the VM folder.</summary>
    public const string UBootFileName = "u-boot.bin";

    /// <summary>
    /// The VM: <paramref name="sdDisk"/> (normally a qcow2 overlay over the image, <see cref="SdCardSize"/>
    /// large) on the SD slot, NAT network, the console in the program's console window. It boots the kernel
    /// directly, or through U-Boot with <paramref name="throughUBoot"/> (or when there is no kernel); both
    /// sets of files are kept so the editor can switch.
    /// </summary>
    public VmConfig CreateConfig(ArchitectureProfile profile, string name, string sdDisk, DiskFormat sdFormat, SdBootFiles files, bool throughUBoot = false)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(profile);
        var config = VmConfig.CreateFor(profile, name);
        config.MemoryMb = MemoryMb ?? profile.DefaultMemoryMb;
        // xilinx-zynq-a9: one core. With -kernel and -smp 2 it writes its secondary-CPU stub over the boot
        // stub at address 0 and QEMU refuses to start ("Some ROM regions are overlapping").
        // AMD/Xilinx's arm-generic-fdt-7series: the cores of the device tree (Zynq-7000 has one or two).
        config.Cores = profile.Build == QemuBuild.Xilinx ? Math.Clamp(CpuCount ?? profile.DefaultCores, 1, 2) : 1;
        config.Disks.Add(new VmDisk { Path = sdDisk, Format = sdFormat });
        config.KernelPath = files.Kernel;
        config.DtbPath = files.DeviceTree;
        if (UBoot is not null && files.UBoot is not null)
        {
            config.BootloaderPath = files.UBoot;
            config.BootloaderAddress = UBoot.LoadAddress;
            config.BootloaderEntry = UBoot.EntryAddress;
            config.BootloaderFiles = files.UBootFiles?.ToList() ?? [];
            config.BootFromBootloader = throughUBoot || files.Kernel is null;
        }

        config.InitrdPath = files.Ramdisk;
        config.KernelArguments = BootArguments;
        config.Network = NetworkMode.User;
        // The board has no screen: the console is the program's own console window, no QEMU window.
        config.Display = DisplayMode.None;
        config.SerialConsole = SerialConsoleMode.Builtin;
        config.ConsoleSerialPort = ConsoleSerialPort;
        config.UsbTablet = false;
        return config;
    }

    /// <summary>The cpu nodes under /cpus of a device tree; null when there are none.</summary>
    public static int? CountCpus(DtNode root) =>
        DeviceTree.Find(root, "/cpus") is { } cpus
        && cpus.Children.Count(c => c.Name == "cpu" || c.Name.StartsWith("cpu@", StringComparison.Ordinal)) is var n and > 0
            ? n
            : null;

    private ZynqSdImage Fail(SdImageError error, string? detail = null)
    {
        Error = error;
        ErrorDetail = detail;
        return this;
    }

    private void ReadBootPartition(FatVolume boot)
    {
        // Files of the root folder, then of /boot (some distributions keep them there).
        var files = new List<(string Path, FatEntry Entry)>();
        foreach (var folder in new[] { string.Empty, "boot" })
        {
            files.AddRange(boot.List(folder).Where(e => !e.IsDirectory).Select(e => (folder.Length == 0 ? e.Name : folder + "/" + e.Name, e)));
        }

        (string Path, FatEntry Entry)? Named(IEnumerable<string> names) =>
            names.SelectMany(n => files.Where(f => string.Equals(f.Entry.Name, n, StringComparison.OrdinalIgnoreCase)))
                .Select(f => ((string, FatEntry)?)f)
                .FirstOrDefault();

        byte[]? bootBin = null;
        ZynqBootImage? bootImage = null;
        if (files.FirstOrDefault(f => string.Equals(f.Entry.Name, "BOOT.BIN", StringComparison.OrdinalIgnoreCase)) is { Entry: not null } bootBinFile)
        {
            Notes.Add(SdImageNote.BootBinIgnored);
            if (bootBinFile.Entry.Size < MaxBootBinSize)
            {
                bootBin = boot.ReadAll(bootBinFile.Entry);
                bootImage = ZynqBootImage.Parse(bootBin);
            }

            if (bootImage is { IsZynqMp: true })
            {
                Fail(SdImageError.NotZynq7000);
                return;
            }

            if (bootImage?.IsEncrypted == true)
            {
                Notes.Add(SdImageNote.BootBinEncrypted);
            }

            UBoot = bootImage?.ExtractHandoff(bootBin!);
            UBootFiles = UBoot is null ? [] : bootImage!.ExtractFsblLoads(bootBin!);

            // U-Boot's SPL as BOOT.BIN (mkimage -T zynqimage) holds no U-Boot: on the board it loads
            // u-boot.img (u-boot.itb) from the FAT partition. Start that one in place of the SPL. It is
            // found by its header, whatever its name: the usual names are only tried first.
            if (UBoot is null && bootImage?.IsEncrypted != true)
            {
                UBoot = FindUBootProper(boot, files);
                UBootAfterSpl = UBoot is not null;
            }
        }
        else if (RaspberryPiFiles.Count(name => files.Any(f => string.Equals(f.Entry.Name, name, StringComparison.OrdinalIgnoreCase))) >= 2
                 || files.Any(f => f.Entry.Name.StartsWith("bcm27", StringComparison.OrdinalIgnoreCase) && f.Entry.Name.EndsWith(".dtb", StringComparison.OrdinalIgnoreCase)))
        {
            // Raspberry Pi firmware (bootcode.bin, start*.elf, kernel*.img, bcm27xx-*.dtb): not a Zynq card.
            Fail(SdImageError.OtherBoard, "Raspberry Pi");
            return;
        }

        // The boot script / uEnv.txt: kernel command line and the names of the files U-Boot loads.
        string? script = null;
        if (Named(ScriptNames) is { } scriptFile && scriptFile.Entry.Size < 1 << 20)
        {
            script = UBootImage.ScriptText(boot.ReadAll(scriptFile.Entry));
        }

        string? uEnv = null;
        if (Named(["uEnv.txt"]) is { } uEnvFile && uEnvFile.Entry.Size < 1 << 20)
        {
            uEnv = System.Text.Encoding.UTF8.GetString(boot.ReadAll(uEnvFile.Entry));
        }

        var referenced = (script ?? string.Empty) + "\n" + (uEnv ?? string.Empty);
        bool IsReferenced(string name) => referenced.Contains(name, StringComparison.OrdinalIgnoreCase);

        // 1. A FIT image (PetaLinux image.ub, mkimage's fit.itb, Yocto's fitImage): kernel + device tree
        //    (+ ramdisk) in one file. The one the boot script loads first, then the usual names; any file
        //    that is a flattened device tree but not a .dtb may be one, whatever its name.
        var fitConfiguration = FitConfiguration(script, uEnv);
        foreach (var fitFile in FitCandidates(boot, files, IsReferenced))
        {
            if (!ReadFit(boot.ReadAll(fitFile.Entry), fitFile.Path, fitConfiguration))
            {
                return;
            }

            if (Kernel is not null)
            {
                break;
            }
        }

        // 2. Separate files: those the boot script loads first, then the usual names.
        if (Kernel is null)
        {
            var kernel = files.Where(f => KernelNames.Contains(f.Entry.Name, StringComparer.OrdinalIgnoreCase)).OrderBy(f => IsReferenced(f.Entry.Name) ? 0 : 1).ThenBy(f => Array.FindIndex(KernelNames, n => string.Equals(n, f.Entry.Name, StringComparison.OrdinalIgnoreCase))).FirstOrDefault();
            if (kernel.Entry is not null)
            {
                var data = boot.ReadAll(kernel.Entry);
                Kernel = new BootFile(KernelFileName(data), data, kernel.Path);
            }
        }

        if (DeviceTreeFile is null)
        {
            var dtbs = files.Where(f => f.Entry.Name.EndsWith(".dtb", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => IsReferenced(f.Entry.Name) ? 0 : 1)
                .ThenBy(f => Array.FindIndex(DeviceTreeNames, n => string.Equals(n, f.Entry.Name, StringComparison.OrdinalIgnoreCase)) is var i and >= 0 ? i : DeviceTreeNames.Length)
                .ThenBy(f => f.Entry.Name.Contains("zynq", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ToList();
            if (dtbs.Count > 0)
            {
                DeviceTreeFile = new BootFile("system.dtb", boot.ReadAll(dtbs[0].Entry), dtbs[0].Path);
            }
        }

        // 3. PetaLinux 2020+ puts system.dtb into BOOT.BIN as a data partition (the FSBL loads it at 0x100000).
        if (DeviceTreeFile is null && bootImage is not null && bootImage.FindDeviceTree(bootBin!) is { } bootDtb)
        {
            DeviceTreeFile = new BootFile("system.dtb", bootDtb.Data, "BOOT.BIN: " + (bootDtb.Name ?? "dtb"));
        }

        var linuxPartition = Partitions.FirstOrDefault(p => p.Kind == PartitionKind.Linux)
                             ?? Partitions.Skip(1).FirstOrDefault(p => p.Kind == PartitionKind.Other);
        if (Ramdisk is null && Named(RamdiskNames) is { } ramdisk && (IsReferenced(ramdisk.Entry.Name) || linuxPartition is null))
        {
            Ramdisk = RamdiskFile(boot.ReadAll(ramdisk.Entry), ramdisk.Path);
        }

        // Without a kernel the card can still boot through U-Boot, which loads it (e.g. from the root file system).
        if (Kernel is null && UBoot is null)
        {
            Fail(SdImageError.NoKernel);
            return;
        }

        if (DeviceTreeFile is null)
        {
            Fail(SdImageError.NoDeviceTree);
            return;
        }

        DtNode? tree = null;
        try
        {
            tree = DeviceTree.Parse(DeviceTreeFile.Data);
        }
        catch (InvalidDataException)
        {
            Notes.Add(SdImageNote.NotZynqDeviceTree);
        }

        if (tree is not null)
        {
            var compatible = tree.Get("compatible") is { } c ? DeviceTree.Strings(c) : [];
            if (compatible.Any(s => s.Contains("zynqmp", StringComparison.OrdinalIgnoreCase)))
            {
                Fail(SdImageError.NotZynq7000);
                return;
            }

            if (!compatible.Any(s => s.Contains("zynq", StringComparison.OrdinalIgnoreCase))
                && !DeviceTree.All(tree).Any(n => n.Get("compatible") is { } nc && DeviceTree.Strings(nc).Any(IsZynqDevice)))
            {
                // Neither the board nor any of its devices is Zynq: another SoC's card.
                Fail(SdImageError.OtherBoard, tree.GetString("model") ?? (compatible is [var first, ..] ? first : "?"));
                return;
            }

            if (!compatible.Any(s => s.Contains("zynq-7000", StringComparison.OrdinalIgnoreCase)))
            {
                Notes.Add(SdImageNote.NotZynqDeviceTree);
            }

            // PetaLinux puts PL devices under amba_pl; an fpga-region only counts when it has devices
            // (zynq-7000.dtsi itself has an empty "fpga-full").
            if (tree.Children.Any(n => n.Name.StartsWith("amba_pl", StringComparison.Ordinal)
                                       || (n.Name.StartsWith("fpga", StringComparison.Ordinal) && n.Children.Count > 0)))
            {
                Notes.Add(SdImageNote.ProgrammableLogic);
            }

            MemoryMb = ReadMemoryMb(tree);
            CpuCount = CountCpus(tree);
            OriginalDeviceTree = DeviceTreeFile;
            if (MovePhyToQemuAddress(tree, DeviceTreeFile.Data) is { } patched)
            {
                DeviceTreeFile = DeviceTreeFile with { Data = patched };
                Notes.Add(SdImageNote.PhyAddressMoved);
            }
        }

        // Kernel command line: boot script, uEnv.txt, the device tree's /chosen, or a default.
        // U-Boot imports uEnv.txt first and then runs boot.scr; both may set and use variables.
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        var uEnvSetsArgs = RunAssignments(uEnv, UEnvAssignment(), isScript: false, environment);
        var scriptSetsArgs = RunAssignments(script, ScriptAssignment(), isScript: true, environment);
        if ((scriptSetsArgs || uEnvSetsArgs) && environment.TryGetValue("bootargs", out var arguments) && arguments.Length > 0)
        {
            (BootArguments, BootArgumentsFrom) = (arguments, scriptSetsArgs ? BootArgumentsSource.BootScript : BootArgumentsSource.UEnv);
        }
        else if (tree is not null && DeviceTree.Find(tree, "/chosen")?.GetString("bootargs") is { Length: > 0 } fromTree)
        {
            (BootArguments, BootArgumentsFrom) = (fromTree.Trim(), BootArgumentsSource.DeviceTree);
        }
        else
        {
            BootArguments = Ramdisk is null && linuxPartition is not null
                ? $"{DefaultConsole} root=/dev/mmcblk0p{linuxPartition.Number.ToString(CultureInfo.InvariantCulture)} rw rootwait"
                : DefaultConsole;
            BootArgumentsFrom = BootArgumentsSource.Default;
        }

        ConsoleUart = tree is null ? null : FindConsoleUart(tree, BootArguments);
        if (ConsoleUart is null)
        {
            Notes.Add(SdImageNote.ConsoleUnknown);
        }
    }

    /// <summary>
    /// Files of the boot partition that may be FIT images, the likeliest first: those with a FIT name or
    /// extension, and any other file that starts like a device tree but is not a .dtb/.dtbo.
    /// </summary>
    private static List<(string Path, FatEntry Entry)> FitCandidates(FatVolume boot, List<(string Path, FatEntry Entry)> files, Func<string, bool> isReferenced)
    {
        static bool HasFitName(string name) =>
            FitNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            || FitExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            || name.StartsWith("fitImage", StringComparison.OrdinalIgnoreCase);

        bool StartsLikeDeviceTree(FatEntry entry) =>
            entry.Size >= 40 && DeviceTree.IsDeviceTree(boot.ReadStart(entry, 40));

        return files
            .Where(f => f.Entry.Size is > 0 and <= FatVolume.MaxFileSize)
            .Where(f => HasFitName(f.Entry.Name)
                        || (!f.Entry.Name.EndsWith(".dtb", StringComparison.OrdinalIgnoreCase)
                            && !f.Entry.Name.EndsWith(".dtbo", StringComparison.OrdinalIgnoreCase)
                            && StartsLikeDeviceTree(f.Entry)))
            .OrderBy(f => isReferenced(f.Entry.Name) ? 0 : 1)
            .ThenBy(f => Array.FindIndex(FitNames, n => string.Equals(n, f.Entry.Name, StringComparison.OrdinalIgnoreCase)) is var i and >= 0 ? i : FitNames.Length)
            .ThenBy(f => HasFitName(f.Entry.Name) ? 0 : 1)
            .ToList();
    }

    /// <summary>
    /// The FIT configuration the boot script asks for ("bootm 0x10000000#conf-zynq-zybo.dtb"), with its
    /// U-Boot variables expanded; null when it boots the default one.
    /// </summary>
    private static string? FitConfiguration(string? script, string? uEnv)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        RunAssignments(uEnv, UEnvAssignment(), isScript: false, environment);
        RunAssignments(script, ScriptAssignment(), isScript: true, environment);
        string? configuration = null;
        foreach (Match m in BootmArgument().Matches((uEnv ?? string.Empty) + "\n" + (script ?? string.Empty)))
        {
            var address = Variable().Replace(m.Groups["a"].Value, v => environment.GetValueOrDefault(v.Groups["n"].Value, string.Empty));
            if (address.Split('#') is [_, var name, ..] && name.Length > 0)
            {
                configuration = name;
            }
        }

        return configuration;
    }

    /// <summary>
    /// Takes kernel, device tree and ramdisk of a FIT image's configuration: <paramref name="configurationName"/>
    /// when it has one by that name, else the default one.
    /// </summary>
    private bool ReadFit(byte[] fit, string fileName, string? configurationName = null)
    {
        DtNode root;
        try
        {
            root = DeviceTree.Parse(fit);
        }
        catch (InvalidDataException)
        {
            // A legacy uImage named image.ub: use it as the kernel.
            if (UBootImage.Type(fit) == UBootImage.TypeKernel)
            {
                Kernel = new BootFile("uImage", fit, fileName);
            }

            return true;
        }

        if (DeviceTree.Find(root, "/images") is not { } images)
        {
            return true;
        }

        var configurations = DeviceTree.Find(root, "/configurations");
        var config = (configurationName is null ? null : configurations?.Child(configurationName))
                     ?? configurations?.Child(configurations.GetString("default") ?? string.Empty)
                     ?? configurations?.Children.FirstOrDefault();
        DtNode? Image(string property, params string[] types) =>
            (config?.GetString(property) is { } name ? images.Child(name) : null)
            ?? (config is null ? images.Children.FirstOrDefault(i => types.Contains(i.GetString("type"))) : null);

        var kernel = Image("kernel", "kernel", "kernel_noload");
        var fdt = Image("fdt", "flat_dt");
        var ramdisk = Image("ramdisk", "ramdisk");
        if (kernel?.GetString("arch") is "arm64" or "aarch64")
        {
            Fail(SdImageError.NotZynq7000);
            return false;
        }

        foreach (var (node, slot) in new[] { (kernel, 0), (fdt, 1), (ramdisk, 2) })
        {
            if (node is null)
            {
                continue;
            }

            var data = FitData(fit, node);
            if (data is null)
            {
                continue;
            }

            var compression = node.GetString("compression") ?? "none";
            if (slot == 0 && compression == "gzip")
            {
                data = Gunzip(data);
            }
            else if (slot != 2 && compression != "none")
            {
                // A compressed ramdisk is fine: Linux unpacks a gzip'ed initramfs itself.
                Fail(SdImageError.UnsupportedCompression, compression);
                return false;
            }

            var source = $"{fileName}: {node.Name}";
            switch (slot)
            {
                case 0:
                    Kernel = new BootFile(KernelFileName(data), data, source);
                    break;
                case 1:
                    DeviceTreeFile = new BootFile("system.dtb", data, source);
                    break;
                default:
                    Ramdisk = RamdiskFile(data, source);
                    break;
            }
        }

        return true;
    }

    /// <summary>
    /// U-Boot proper on the boot partition, recognised by its header: a legacy image of type firmware for
    /// OS U-Boot, or a FIT with such a firmware image. The usual names (u-boot.img...) are tried first.
    /// </summary>
    private static LoadableImage? FindUBootProper(FatVolume boot, List<(string Path, FatEntry Entry)> files)
    {
        var candidates = files
            .Where(f => f.Entry.Size is > UBootImage.HeaderSize and < MaxBootBinSize
                        && !string.Equals(f.Entry.Name, "BOOT.BIN", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => Array.FindIndex(UBootProperNames, n => string.Equals(n, f.Entry.Name, StringComparison.OrdinalIgnoreCase)) is var i and >= 0 ? i : UBootProperNames.Length);
        foreach (var (path, entry) in candidates)
        {
            var head = boot.ReadStart(entry, UBootImage.HeaderSize);
            var legacy = UBootImage.IsUBootFirmware(head);
            if (!legacy && !DeviceTree.IsDeviceTree(head))
            {
                continue;
            }

            if (UBootProper(boot.ReadAll(entry), path) is { } uBoot)
            {
                return uBoot;
            }
        }

        return null;
    }

    /// <summary>
    /// U-Boot proper as the SPL loads it: a legacy image (type firmware), or a FIT (SPL_LOAD_FIT) whose
    /// configuration names the firmware and its device tree. The SPL puts the device tree right after
    /// U-Boot, where U-Boot looks for it (OF_SEPARATE): the same is done here.
    /// </summary>
    internal static LoadableImage? UBootProper(byte[] data, string name)
    {
        if (UBootImage.Firmware(data, name) is { } legacy)
        {
            return legacy;
        }

        DtNode root;
        try
        {
            root = DeviceTree.Parse(data);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        if (DeviceTree.Find(root, "/images") is not { } images)
        {
            return null;
        }

        var configurations = DeviceTree.Find(root, "/configurations");
        var config = configurations?.Child(configurations.GetString("default") ?? string.Empty)
                     ?? configurations?.Children.FirstOrDefault();
        var firmware = (config?.GetString("firmware") is { } firmwareName ? images.Child(firmwareName) : null)
                       ?? images.Children.FirstOrDefault(i => i.GetString("type") == "firmware");
        if (firmware is null || firmware.GetString("type") != "firmware" || firmware.GetString("os") != "u-boot"
            || (firmware.GetString("compression") ?? "none") != "none"
            || firmware.GetUInt32("load") is not { } load || FitData(data, firmware) is not { } code)
        {
            return null;
        }

        var fdt = config?.GetString("fdt") is { } fdtName ? images.Child(fdtName) : null;
        if (fdt is not null && (fdt.GetString("compression") ?? "none") == "none" && FitData(data, fdt) is { } tree)
        {
            var merged = new byte[((code.Length + 7) & ~7) + tree.Length];
            code.CopyTo(merged, 0);
            tree.CopyTo(merged, merged.Length - tree.Length);
            code = merged;
        }

        return new LoadableImage(name, code, load, firmware.GetUInt32("entry") ?? load);
    }

    /// <summary>"data", or external data ("data-offset" after the tree, "data-position" from the start).</summary>
    private static byte[]? FitData(byte[] fit, DtNode image)
    {
        if (image.Get("data") is { } inline)
        {
            return inline;
        }

        if (image.GetUInt32("data-size") is not { } size)
        {
            return null;
        }

        long start = image.GetUInt32("data-position") is { } position
            ? position
            : image.GetUInt32("data-offset") is { } offset ? ((DeviceTree.TotalSize(fit) + 3) & ~3) + (long)offset : -1;
        return start >= 0 && start + size <= fit.Length ? fit.AsSpan((int)start, (int)size).ToArray() : null;
    }

    private static byte[] Gunzip(byte[] data)
    {
        using var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>"uImage" for a U-Boot legacy image, "zImage" for a self-decompressing kernel, else "Image".</summary>
    private static string KernelFileName(byte[] data)
    {
        if (UBootImage.IsUImage(data))
        {
            return "uImage";
        }

        // zImage magic 0x016F2818 at offset 0x24 (little-endian).
        return data.Length > 0x28 && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x24)) == 0x016F2818 ? "zImage" : "Image";
    }

    /// <summary>
    /// Runs the variable assignments of a boot script ("setenv name value") or uEnv.txt ("name=value")
    /// in order, expanding ${name} / $name as U-Boot does (an unset variable is empty). Returns whether
    /// "bootargs" was set.
    /// </summary>
    private static bool RunAssignments(string? text, Regex assignment, bool isScript, Dictionary<string, string> environment)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var setsArgs = false;
        foreach (var line in text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            // In a script ';' separates commands; in uEnv.txt it is part of a value (uenvcmd=a; b).
            foreach (var command in isScript ? line.Split(';') : [line])
            {
                var m = assignment.Match(command);
                if (!m.Success)
                {
                    continue;
                }

                var name = m.Groups["k"].Value;
                var value = m.Groups["v"].Value.Trim();
                if (value.Length >= 2 && (value[0] is '\'' or '"') && value[^1] == value[0])
                {
                    value = value[1..^1];
                }

                value = Spaces().Replace(Variable().Replace(value, v => environment.GetValueOrDefault(v.Groups["n"].Value, string.Empty)), " ").Trim();
                if (value.Length == 0)
                {
                    environment.Remove(name);
                }
                else
                {
                    environment[name] = value;
                }

                setsArgs |= name == "bootargs";
            }
        }

        return setsArgs;
    }

    /// <summary>The ramdisk without a U-Boot header ("uInitrd", "uramdisk.image.gz"): QEMU gets the cpio itself.</summary>
    private static BootFile RamdiskFile(byte[] data, string source)
    {
        if (UBootImage.Type(data) == UBootImage.TypeRamdisk)
        {
            var size = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12)), (uint)(data.Length - UBootImage.HeaderSize));
            data = data.AsSpan(UBootImage.HeaderSize, size).ToArray();
        }

        return new BootFile("ramdisk.img", data, source);
    }

    /// <summary>
    /// A copy of the device tree whose GEM0 PHY is at <see cref="QemuGemPhyAddress"/>; null when it is there
    /// already or the tree does not describe one. Only the "reg" value changes (same length), in place.
    /// </summary>
    private static byte[]? MovePhyToQemuAddress(DtNode tree, byte[] blob)
    {
        var gem = DeviceTree.All(tree).FirstOrDefault(n =>
            n.Name.StartsWith("ethernet@", StringComparison.Ordinal) && string.Equals(n.UnitAddress, "e000b000", StringComparison.OrdinalIgnoreCase));
        if (gem is null || gem.GetString("status") == "disabled")
        {
            return null;
        }

        var phy = gem.GetUInt32("phy-handle") is { } handle ? DeviceTree.ByPhandle(tree, handle) : null;
        phy ??= DeviceTree.All(gem).Skip(1).FirstOrDefault(n =>
            n.Name.StartsWith("ethernet-phy", StringComparison.Ordinal) || n.Name.StartsWith("phy@", StringComparison.Ordinal));
        if (phy?.Get("reg") is not { Length: 4 } reg || !phy.PropertyOffsets.TryGetValue("reg", out var offset)
            || BinaryPrimitives.ReadUInt32BigEndian(reg) == QemuGemPhyAddress)
        {
            return null;
        }

        var copy = (byte[])blob.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(offset), QemuGemPhyAddress);
        return copy;
    }

    /// <summary>The UART (0 or 1) of console=ttyPSn (through /aliases/serialN) or of /chosen/stdout-path.</summary>
    public static int? FindConsoleUart(DtNode tree, string bootArguments)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(bootArguments);
        DtNode? uart = null;
        var consoles = ConsoleArgument().Matches(bootArguments);
        if (consoles.Count > 0)
        {
            // The last console= is the one /dev/console goes to.
            uart = DeviceTree.Resolve(tree, "serial" + consoles[^1].Groups["n"].Value);
        }

        if (uart is null && DeviceTree.Find(tree, "/chosen") is { } chosen)
        {
            uart = DeviceTree.Resolve(tree, chosen.GetString("stdout-path") ?? chosen.GetString("linux,stdout-path"));
        }

        return uart?.UnitAddress?.ToLowerInvariant() switch
        {
            "e0000000" => 0,
            "e0001000" => 1,
            _ => null,
        };
    }

    private static int? ReadMemoryMb(DtNode tree)
    {
        var memory = tree.Children.FirstOrDefault(n => n.Name == "memory" || n.Name.StartsWith("memory@", StringComparison.Ordinal));
        if (memory?.Get("reg") is not { } reg)
        {
            return null;
        }

        var addressCells = (int)(tree.GetUInt32("#address-cells") ?? 1);
        var sizeCells = (int)(tree.GetUInt32("#size-cells") ?? 1);
        if (addressCells is < 1 or > 2 || sizeCells is < 1 or > 2 || reg.Length < (addressCells + sizeCells) * 4)
        {
            return null;
        }

        var span = reg.AsSpan(addressCells * 4);
        var size = sizeCells == 2 ? BinaryPrimitives.ReadUInt64BigEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span);
        var mb = size / (1024 * 1024);
        return mb is >= 128 and <= 2048 ? (int)mb : null;
    }

    [GeneratedRegex(@"^\s*(?:setenv|env\s+set)\s+(?<k>[A-Za-z0-9_.-]+)(?:\s+(?<v>.*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptAssignment();

    [GeneratedRegex(@"^\s*(?<k>[A-Za-z0-9_.-]+)\s*=(?<v>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex UEnvAssignment();

    [GeneratedRegex(@"\$\{(?<n>[A-Za-z0-9_.-]+)\}|\$(?<n>[A-Za-z0-9_]+)", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\bbootm\s+(?<a>[^\s;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex BootmArgument();

    [GeneratedRegex(@"console=ttyPS(?<n>\d)", RegexOptions.CultureInvariant)]
    private static partial Regex ConsoleArgument();
}
