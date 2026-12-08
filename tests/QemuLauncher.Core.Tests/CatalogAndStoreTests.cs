using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.Core.Tests;

public sealed class CatalogAndStoreTests
{
    [Fact]
    public void Built_in_architectures_are_x86_64_aarch64_arm_and_zynq()
    {
        var catalog = new ArchitectureCatalog(null);
        Assert.Equal(["x86_64", "aarch64", "arm", "armhf-zynq", "armhf-zynq-xilinx"], catalog.All.Select(p => p.Id).ToList());
        Assert.True(catalog.All.All(p => p.IsBuiltIn));
        Assert.Equal("qemu-system-arm.exe", catalog.Find("ARM")!.ExecutableFileName);

        // Only the AMD/Xilinx profile runs on AMD/Xilinx's QEMU: its board model is in qemu-system-aarch64.
        Assert.Equal(["armhf-zynq-xilinx"], catalog.All.Where(p => p.Build == QemuBuild.Xilinx).Select(p => p.Id));
        var xilinx = catalog.Find(ArchitectureCatalog.ZynqXilinxId)!;
        Assert.Equal("qemu-system-aarch64.exe", xilinx.ExecutableFileName);
        Assert.StartsWith("arm-generic-fdt-7series", xilinx.DefaultMachine, StringComparison.Ordinal);
        Assert.Equal(2, xilinx.DefaultCores);
        Assert.Equal(StorageBus.Sd, xilinx.DiskBus);
    }

    [Fact]
    public void Build_survives_saving_a_profile()
    {
        using var temp = new TempDir();
        var file = temp.File("architectures.json");
        var copy = new ArchitectureCatalog(file).Find(ArchitectureCatalog.ZynqXilinxId)!.Clone();
        copy.Id = "my-zynq";
        new ArchitectureCatalog(file).Save(copy);
        Assert.Equal(QemuBuild.Xilinx, new ArchitectureCatalog(file).Find("my-zynq")!.Build);
    }

    [Fact]
    public void User_profiles_are_saved_override_and_can_be_removed()
    {
        using var temp = new TempDir();
        var file = temp.File("architectures.json");
        var catalog = new ArchitectureCatalog(file);

        var riscv = ArchitectureCatalog.Templates.First(t => t.Id == "riscv64").Clone();
        catalog.Save(riscv);
        var x86 = catalog.Find("x86_64")!.Clone();
        x86.DefaultMemoryMb = 8192;
        x86.Accelerators = ["tcg"];
        catalog.Save(x86);

        var reloaded = new ArchitectureCatalog(file);
        Assert.Equal(["x86_64", "aarch64", "arm", "armhf-zynq", "armhf-zynq-xilinx", "riscv64"], reloaded.All.Select(p => p.Id).ToList());
        var overridden = reloaded.Find("x86_64")!;
        Assert.Equal(8192, overridden.DefaultMemoryMb);
        Assert.False(overridden.IsBuiltIn);
        Assert.True(ArchitectureCatalog.IsOverride(overridden));
        Assert.Equal(StorageBus.Virtio, reloaded.Find("riscv64")!.DiskBus);

        Assert.True(reloaded.Reset("x86_64"));
        Assert.True(new ArchitectureCatalog(file).Find("x86_64")!.IsBuiltIn);
        Assert.False(reloaded.Reset("riscv64"));

        Assert.True(reloaded.Remove("riscv64"));
        Assert.Null(new ArchitectureCatalog(file).Find("riscv64"));
        Assert.False(reloaded.Remove("nope"));
    }

    [Fact]
    public void Built_in_architectures_can_be_deleted_and_added_back()
    {
        using var temp = new TempDir();
        var file = temp.File("architectures.json");
        var catalog = new ArchitectureCatalog(file);
        var zynq = catalog.Find("armhf-zynq")!.Clone();

        // A changed built-in is deleted completely, not just reset.
        var changed = zynq.Clone();
        changed.DefaultMemoryMb = 1024;
        catalog.Save(changed);
        Assert.True(catalog.Remove("armhf-zynq"));
        Assert.Null(catalog.Find("armhf-zynq"));
        Assert.False(catalog.Remove("armhf-zynq"));

        var reloaded = new ArchitectureCatalog(file);
        Assert.Equal(["x86_64", "aarch64", "arm", "armhf-zynq-xilinx"], reloaded.All.Select(p => p.Id).ToList());
        Assert.Equal(["armhf-zynq"], reloaded.HiddenBuiltIn);

        // Added back from its template unchanged: the built-in profile again, not an override.
        reloaded.Save(zynq);
        Assert.True(reloaded.Find("armhf-zynq")!.IsBuiltIn);
        Assert.Empty(new ArchitectureCatalog(file).HiddenBuiltIn);
        Assert.StartsWith("[", File.ReadAllText(file).TrimStart(), StringComparison.Ordinal);
    }

    [Fact]
    public void Old_architectures_file_without_deleted_list_still_loads()
    {
        using var temp = new TempDir();
        var file = temp.File("architectures.json");
        var riscv = ArchitectureCatalog.Templates.First(t => t.Id == "riscv64");
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new[] { riscv }, QemuJson.Options));
        var catalog = new ArchitectureCatalog(file);
        Assert.NotNull(catalog.Find("riscv64"));
        Assert.Equal(6, catalog.All.Count);
    }

    [Theory]
    [InlineData("riscv64", true)]
    [InlineData("my-arch_2", true)]
    [InlineData("1abc", false)]
    [InlineData("a b", false)]
    [InlineData("..\\x", false)]
    [InlineData("", false)]
    public void Architecture_ids_are_validated(string id, bool valid) => Assert.Equal(valid, ArchitectureCatalog.IsValidId(id));

    [Fact]
    public void Vm_store_saves_loads_and_keeps_disks_on_delete()
    {
        using var temp = new TempDir();
        var store = new VmStore(Path.Combine(temp.Path, "vms"));
        var config = VmConfig.CreateFor(ArchitectureCatalog.BuiltIn[1], "Debian: ARM?");
        config.Disks.Add(new VmDisk { Path = "disk.qcow2", Bus = StorageBus.Nvme });
        config.PortForwards.Add(new PortForward { HostPort = 2222, GuestPort = 22 });
        var folder = store.NewFolderFor(config.Name);
        Assert.Equal("Debian_ ARM_", Path.GetFileName(folder));

        var stored = new StoredVm(config, folder);
        VmStore.Save(stored);
        File.WriteAllText(Path.Combine(folder, "disk.qcow2"), "x");
        Assert.Equal("Debian_ ARM_ (2)", Path.GetFileName(store.NewFolderFor(config.Name)));

        var loaded = store.LoadAll().Single();
        Assert.Equal(config.Id, loaded.Config.Id);
        Assert.Equal("aarch64", loaded.Config.ArchitectureId);
        Assert.Equal(StorageBus.Nvme, loaded.Config.Disks[0].Bus);
        Assert.Equal(2222, loaded.Config.PortForwards[0].HostPort);

        VmStore.Delete(loaded, deleteFiles: false);
        Assert.Empty(store.LoadAll());
        Assert.True(File.Exists(Path.Combine(folder, "disk.qcow2")));
    }

    [Theory]
    [InlineData("CON", "CON_")]
    [InlineData("  ...  ", "VM")]
    [InlineData("a/b\\c", "a_b_c")]
    public void Folder_names_are_safe(string name, string expected) => Assert.Equal(expected, VmStore.SafeFolderName(name));

    [Fact]
    public void Installation_layouts_are_recognized()
    {
        using var temp = new TempDir();

        // MSYS2 / portable: bin + share\qemu.
        var portable = Path.Combine(temp.Path, "portable");
        Directory.CreateDirectory(Path.Combine(portable, "bin"));
        Directory.CreateDirectory(Path.Combine(portable, "share", "qemu"));
        foreach (var exe in new[] { "qemu-system-x86_64.exe", "qemu-system-x86_64w.exe", "qemu-system-arm.exe", "qemu-img.exe" })
        {
            File.WriteAllText(Path.Combine(portable, "bin", exe), string.Empty);
        }

        File.WriteAllText(Path.Combine(portable, "share", "qemu", "bios-256k.bin"), string.Empty);
        var qemu = QemuInstallation.TryOpen(portable)!;
        Assert.Equal(Path.Combine(portable, "bin"), qemu.BinFolder);
        Assert.Equal(Path.Combine(portable, "share", "qemu"), qemu.DataFolder);
        Assert.Equal(["arm", "x86_64"], qemu.EmulatedArchitectures.ToList());
        Assert.NotNull(qemu.ImageTool);

        Assert.Null(QemuInstallation.TryOpen(temp.Path));
        Assert.Null(QemuInstallation.TryOpen(Path.Combine(temp.Path, "nope")));
    }
}
