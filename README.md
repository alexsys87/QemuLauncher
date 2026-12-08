# QEMU Launcher

Графическая оболочка для запуска [QEMU](https://www.qemu.org/) в Windows на WPF (.NET 8 / 10) в стиле Fluent
([WPF-UI](https://github.com/lepoco/wpfui)): светлая/тёмная/системная тема, русский и английский интерфейс,
MSI-установщик, автообновление из релизов GitHub.

## Возможности

- **Виртуальные машины**: создание, запуск, выключение через ACPI, пауза, reset, принудительная остановка
  (управление по QMP), ошибки QEMU видны прямо в карточке машины, лог в `qemu.log` в папке машины.
- **Архитектуры**: встроены x86-64 (`q35`, WHPX → TCG), ARM 64-bit (`virt`, UEFI) ARM 32-bit (`virt`, UEFI) и ARM 32-bit armhf для Xilinx Zynq-7010 (`xilinx-zynq-a9`, Cortex-A9, SD-карта, загрузка по `-kernel`/`-dtb`).
  Любую другую (`qemu-system-riscv64`, `ppc64`, `loongarch64`, …) можно добавить на странице «Архитектуры» —
  из готовой заготовки или копией существующей; встроенные тоже можно менять и сбрасывать.
  Любую архитектуру, в том числе встроенную, можно удалить кнопкой «Удалить архитектуру» под списком;
  встроенная возвращается кнопкой «Добавить» с её шаблоном.
  Списки машин и процессоров можно получить у самого QEMU (`-machine help`, `-cpu help`).
- **Редактор машины**: память, ядра, ускоритель, прошивка (BIOS/UEFI/свой файл), диски (qcow2/raw/vhdx/vmdk/vdi,
  шины VirtIO/IDE-SATA/SCSI/NVMe/USB, создание через `qemu-img`), ISO, прямая загрузка ядра (`-kernel/-initrd/-append/-dtb`) или загрузчика (U-Boot через `-device loader`),
  сеть NAT с пробросом портов, окно GTK/SDL или без окна, доп. аргументы. Внизу — живая командная строка QEMU.
- **Окно консоли**: последовательную консоль машины можно вывести не в окно QEMU, а в терминал программы
  («Последовательная консоль» → «Окно консоли программы»): выделение и копирование, вставка (Ctrl+V,
  правый щелчок), цвета, `vi`/`top`, история; окно открывается при запуске и кнопкой «Консоль» на карточке,
  весь вывод пишется в `console.log`. QEMU отдаёт порт на `127.0.0.1` (`-serial tcp:…,server=on,wait=on`) и ждёт
  подключения программы, так что ни одна строка загрузки не теряется. Терминал — [xterm.js](https://xtermjs.org/)
  (MIT) в Microsoft Edge WebView2 Runtime; без WebView2 показывается простая текстовая консоль.
- **Консоль по Telnet**: ту же консоль можно открыть в [SmarTTY](https://github.com/alexsys87/SmarTTY), PuTTY
  или `telnet` — у машины задаётся «Порт Telnet» (например `4321`), и любой терминал подключается к
  `127.0.0.1:4321` (в SmarTTY: `SmarTTY.exe "/telnet:127.0.0.1:4321"`). Окно консоли программы работает
  одновременно с терминалами. Инструкция: [docs/smartty.md](docs/smartty.md).
- **QEMU**: автопоиск (`Program Files\qemu`, PATH, MSYS2), выбор папки, загрузка и установка:
  - **qemu.weilnetz.de** — официальные сборки для Windows, на которые ссылается qemu.org (установщик NSIS,
    проверка SHA-512, тихая установка `/S /D=…`, для Windows on ARM — каталог `aarch64/`, для 32-разрядной Windows — `w32/`; архитектуру выбирают в списке «Архитектура Windows»);
  - **GitHub Releases (portable zip)** — запасной источник: workflow `qemu-portable.yml` переупаковывает
    QEMU из MSYS2 в самодостаточный zip (x64, ARM64 и 32-разрядный win32 — последний из w32-установщика Stefan Weil, т.к. в MSYS2 32-битного QEMU больше нет), проверяет его запуском и публикует в релиз `qemu-portable`.
    Программа распаковывает его без прав администратора в `%LOCALAPPDATA%\QemuLauncher\qemu\<версия>`.
  - список **«Архитектура»** берётся из профилей архитектур (встроенных и своих, добавленных на странице
    «Архитектуры»). Если в релизе есть лёгкий zip только с нужным эмулятором (`qemu-<версия>-win64-<эмулятор>-portable.zip`,
    для `qemu-system-arm` — `…-win64-arm32-portable.zip`), скачивается он, иначе — полная сборка. После установки
    программа проверяет, что `qemu-system-*.exe` выбранной архитектуры действительно есть.

Каждая машина — папка с `vm.json` (по умолчанию в `Документы\QEMU VMs`), её можно перенести и добавить
кнопкой «Добавить существующую». Свои архитектуры хранятся в `%LOCALAPPDATA%\QemuLauncher\architectures.json`.

Первый запуск сборки QEMU: Actions → **qemu-portable** → Run workflow (дальше раз в месяц сам).

**Образ SD-карты Zynq-7010 одной кнопкой**: «Запустить образ Zynq-7000» на главной странице (или перетащите `.img` на список). Образ запускается на **QEMU от AMD/Xilinx** (машина `arm-generic-fdt-7series`: 2 ядра, плата по дереву устройств с карты, Ethernet и I2C как на плате), который программа при первом запуске сама скачивает с GitHub (релиз `qemu-xilinx`, собирается workflow `qemu-xilinx.yml`) в отдельную папку; если скачать нельзя — на установленном QEMU с `qemu-system-arm` (`xilinx-zynq-a9`, одно ядро). Кнопка принимает только образы плат Zynq-7000: образы Raspberry Pi и других плат отклоняются. Ядро, дерево устройств, ramdisk и аргументы загрузки берутся из загрузочного раздела, в том числе из FIT-образа (`image.ub` PetaLinux, `fit.itb`, `fitImage`). Консоль платы (UART) открывается в окне консоли программы. С флажком «Через U-Boot» (и для карт без ядра на разделе FAT) вместо ядра запускается U-Boot из `BOOT.BIN` (собранного bootgen/PetaLinux) или, если `BOOT.BIN` — это SPL U-Boot, из `u-boot.img` рядом с ним: программа кладёт в память то, что загрузил бы FSBL или SPL (U-Boot, `system.dtb`), выставляет режим загрузки SD и регистры SLCR, а дальше U-Boot грузит карту сам, как на плате. Сам образ не изменяется. Подробно и вручную: [docs/zynq-7010-sd-image.md](docs/zynq-7010-sd-image.md).

## Сборка

Нужен .NET SDK (см. `global.json`); для обоих целевых фреймворков поставьте SDK всех используемых версий.

```powershell
dotnet build QemuLauncher.sln -c Release
dotnet test tests/QemuLauncher.Core.Tests -c Release
dotnet run --project src/QemuLauncher.App -f net10.0-windows
```

Автономный exe (без установленного .NET):

```powershell
dotnet publish src/QemuLauncher.App -f net10.0-windows -p:PublishProfile=win-x64-standalone
```

MSI локально (PowerShell 7, WiX 5):

```powershell
dotnet tool install --global wix --version 5.0.2
wix extension add --global WixToolset.UI.wixext/5.0.2
dotnet publish src/QemuLauncher.App -f net10.0-windows -p:PublishProfile=win-x64-standalone -o publish/standalone
./installer/Build-Msi.ps1 -PublishDirectory publish/standalone -DotNetMajor 10 -ProductVersion 0.1.0
```

## Строки интерфейса

Таблица строк — `src/QemuLauncher.App/Localization/generate_strings.py` (ключ, English, русский).
После правки: `python3 src/QemuLauncher.App/Localization/generate_strings.py` и коммит всех трёх файлов.
В XAML: `Text="{loc:Tr Key}"`, в коде: `Loc.Get("Key")`, `Loc.Format("Key", args)`.

## Релиз

```bash
git tag v0.1.0 && git push origin v0.1.0
```

Workflow `release` собирает варианты, проверяет MSI и публикует релиз с файлами
`QemuLauncher-netN-win-x64.msi`, `…-standalone.zip`, `…-win-x64.zip` и `SHA256SUMS.txt`.
Тег `v1.2.3-beta.1` публикует предварительный релиз.
Программа находит новые релизы в «Настройки → Обновления».

## Сторонние компоненты

- [xterm.js](https://github.com/xtermjs/xterm.js) 6.0.0 и `@xterm/addon-fit` 0.11.0 — MIT,
  `src/QemuLauncher.App/Console/xterm-LICENSE.txt` (текст лицензии встроен и в страницу консоли).
- [Microsoft.Web.WebView2](https://www.nuget.org/packages/Microsoft.Web.WebView2) — элемент WebView2 для WPF.
