using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

using DexTor.Application;
using DexTor.Contracts;
using DexTor.Creator;
using DexTor.SessionHost;

using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// Walks the wizard through every screen of the design and saves each one - the client area,
/// as the mock-ups show it - as a PNG named after the mock-up it is compared with. Runs only
/// when <c>DEXTOR_SCREENSHOTS</c> names a folder; otherwise it does nothing.
/// <c>DEXTOR_SCREENSHOTS_ONLY</c> limits it to names containing that text;
/// <c>DEXTOR_SCREENSHOTS_WINDOW=1</c> also saves each as the whole window ("-window.png").
/// </summary>
public sealed partial class WizardScreenshots
{
    private static readonly long GB = 1024L * 1024 * 1024;

    [Fact]
    public async Task SaveEveryStep()
    {
        var folder = Environment.GetEnvironmentVariable("DEXTOR_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder)) return;
        // The windows live on a thread with a message loop of their own, so every await
        // comes back to it - as in the real launcher.
        var finished = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            // As the launcher runs (SystemAware), so the pictures are at the display's scale.
            WizardDesign.UseSystemDpiOnThisThread();
            var context = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            context.Post(async _ =>
            {
                try
                {
                    await CaptureAsync(folder);
                    finished.SetResult();
                }
                catch (Exception exception)
                {
                    finished.SetException(exception);
                }
                finally
                {
                    System.Windows.Forms.Application.ExitThread();
                }
            }, null);
            System.Windows.Forms.Application.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task;
    }

    private static async Task CaptureAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var language = Environment.GetEnvironmentVariable("DEXTOR_SCREENSHOTS_LANGUAGE") ?? "en";
        var only = Environment.GetEnvironmentVariable("DEXTOR_SCREENSHOTS_ONLY");
        bool Wanted(string name) => string.IsNullOrWhiteSpace(only) || name.Contains(only, StringComparison.OrdinalIgnoreCase);

        async Task Run(string name, Action<Dependencies> configure, Func<LauncherWizardWindow, Func<string, Task>, Task> drive)
        {
            if (!Wanted(name)) return;
            var dependencies = new Dependencies();
            configure(dependencies);
            using var window = new LauncherWizardWindow(new Localizer(language), dependencies.Build())
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-4000, 0)
            };
            window.Show();
            await drive(window, async id => await ShotAsync(window, Path.Combine(folder, id + ".png")));
            window.Hide();
        }

        await Run("220042", _ => { }, async (w, shot) => await shot("220042"));
        // The go button under the pointer, for a close look at its glow.
        await Run("go-hover", _ => { }, async (w, shot) =>
        {
            Hover(w.Controls.Find("WizardPrimaryButton", true).Single(), true);
            await shot("go-hover");
        });
        // The fade frame by frame: in, and out again from half-way.
        await Run("go-fade", _ => { }, async (w, shot) =>
        {
            await Pump(700);
            var button = w.Controls.Find("WizardPrimaryButton", true).Single();
            var root = w.Controls.Find("WizardRoot", true).Single();
            var area = Rectangle.Inflate(root.RectangleToClient(button.RectangleToScreen(button.ClientRectangle)), 40, 30);
            var frame = 0;
            async Task Frames(int milliseconds)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < milliseconds)
                {
                    await Pump(16);
                    using var full = new Bitmap(root.Width, root.Height);
                    root.DrawToBitmap(full, new Rectangle(Point.Empty, root.Size));
                    using var part = full.Clone(area, full.PixelFormat);
                    part.Save(Path.Combine(folder, $"go-fade-{frame++:00}-{clock.ElapsedMilliseconds:000}ms.png"), ImageFormat.Png);
                }
            }

            Hover(button, true);
            await Frames(90);
            Hover(button, false);
            await Frames(260);
        });
        await Run("220057", d => d.Environment = new TaskCompletionSource<LauncherWizardEnvironment>(), async (w, shot) =>
        {
            var advance = w.AdvanceAsync();
            await Pump(600);
            await shot("220057");
        });
        await Run("220105", _ => { }, async (w, shot) =>
        {
            await w.AdvanceAsync();
            await shot("220105");
        });
        await Run("220114", d => d.VirtualizationOff = true, async (w, shot) =>
        {
            await w.AdvanceAsync();
            await shot("220114");
        });
        await Run("220120", d => d.ImageReady = false, async (w, shot) =>
        {
            await w.AdvanceAsync();
            await w.AdvanceAsync();
            await shot("220120");
        });
        foreach (var (id, key, args) in new (string, string, Dictionary<string, string>?)[]
                 {
                     ("220127", LiveImagePreparationService.DownloadFailedKey, null),
                     ("220135", LiveImagePreparationService.SignatureFailedKey, null),
                     ("image-checksum", LiveImagePreparationService.ChecksumFailedKey, null),
                     ("220143", LiveImagePreparationService.NoSpaceKey, new Dictionary<string, string>
                     {
                         ["drive"] = "C:", ["needed_bytes"] = (2 * GB).ToString(System.Globalization.CultureInfo.InvariantCulture),
                         ["available_bytes"] = ((long)(0.8 * GB)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                     })
                 })
        {
            await Run(id, d =>
            {
                d.ImageReady = false;
                d.Prepare = (_, _) => Task.FromResult(new LiveImagePreparationResult(false, null, null, null, 0, "HttpRequestException: No such host is known. (dextoros.com:443)", key, args));
            }, async (w, shot) =>
            {
                await w.AdvanceAsync();
                await w.AdvanceAsync();
                await w.AdvanceAsync();
                await shot(id);
            });
        }

        await Run("220322", d =>
        {
            d.ImageReady = false;
            var hold = new TaskCompletionSource<LiveImagePreparationResult>();
            d.Prepare = async (_, progress) =>
            {
                var total = (long)(1.8 * GB);
                for (var i = 1; i <= 24; i++)
                {
                    progress.Report(new LiveImagePreparationProgress(i * 10_700_000L, total, 65.4 * 1024 * 1024, TimeSpan.FromSeconds(21), LiveImagePreparationService.StageDownload));
                    await Task.Delay(60);
                }

                return await hold.Task;
            };
        }, async (w, shot) =>
        {
            await w.AdvanceAsync();
            await w.AdvanceAsync();
            _ = w.AdvanceAsync();
            await Pump(2400);
            await shot("220322");
        });
        await Run("220510", _ => { }, async (w, shot) =>
        {
            await w.AdvanceAsync();
            await w.AdvanceAsync();
            await shot("220510");
            Click(w, "WizardDetailsToggle");
            await shot("220521");
        });
        await Run("220543", _ => { }, async (w, shot) =>
        {
            await AdvanceTo(w, 3);
            await shot("220543");
            using var dialog = new LauncherWizardWindow.ConfirmationDialog(new Localizer(language),
                new Localizer(language).T("launcher.wizard.usb.confirm_erase", new Dictionary<string, string>
                {
                    ["drive"] = @"F:\", ["disk"] = "3", ["model"] = "Kingston DataTraveler 3.0", ["capacity"] = "57.8 GB"
                }),
                new Localizer(language).T("launcher.wizard.usb.erase_action"), new Localizer(language).T("launcher.wizard.dialog.cancel"), destructive: true);
            await DialogShotAsync(w, dialog, Path.Combine(folder, "220553.png"));
        });
        await Run("220549", d => d.Drives = [], async (w, shot) =>
        {
            await AdvanceTo(w, 3);
            await shot("220549");
        });
        // Not in the mock-ups: a slow stick, the tallest USB page - it must fit without scroll bars.
        await Run("usb-slow", d => d.Drives =
        [
            new UsbDriveSnapshot(@"Z:\", "", "FAT32", 7_838_000_000, 5_905_000_000, true, true,
                new UsbPhysicalIdentity(5, "id-z", "serial-z", 7_838_000_000, "USB", "JetFlash Transcend 8GB", false, false, false),
                AccessSpeed: new UsbAccessSpeedResult(6.0, 25.3))
        ], async (w, shot) =>
        {
            await AdvanceTo(w, 3);
            await shot("usb-slow");
        });
        await Run("220600", d => d.Drives =
        [
            new UsbDriveSnapshot(@"E:\", "WD Elements", "NTFS", (long)(1.8 * 1024 * GB), (long)(1.2 * 1024 * GB), true, true,
                new UsbPhysicalIdentity(4, "id-e", "serial-e", (long)(1.8 * 1024 * GB), "USB", "WD Elements", false, false, false), IsExternalDisk: true)
        ], async (w, shot) =>
        {
            await AdvanceTo(w, 3);
            await shot("220600");
        });
        foreach (var (id, stage, done) in new[] { ("220613", UsbProvisioningStage.CleaningDisk, 0L), ("220620", UsbProvisioningStage.WritingSystemImage, 131_100_000L) })
        {
            await Run(id, d =>
            {
                d.Create = async (_, progress) =>
                {
                    for (var i = 0; i < 12; i++)
                    {
                        progress.Report(new CreatorActionService.CreatorStepProgress(
                            stage == UsbProvisioningStage.CleaningDisk ? CreatorStep.FormatUsb : CreatorStep.WriteSystemImage,
                            CreatorActionService.CreatorStepStatus.Info, UsbProvisionerClient.StageMessageKey(stage),
                            BytesDone: done == 0 ? 0 : done / 12 * (i + 1), BytesTotal: done == 0 ? 0 : (long)(1.8 * GB)));
                        await Task.Delay(80);
                    }

                    return await new TaskCompletionSource<CreatorActionService.CreateUsbResult>().Task;
                };
            }, async (w, shot) =>
            {
                await AdvanceTo(w, 3);
                _ = w.AdvanceAsync();
                await Pump(1600);
                await shot(id);
                if (id == "220620")
                {
                    var localizer = new Localizer(language);
                    using var dialog = new LauncherWizardWindow.ConfirmationDialog(localizer, localizer.T("launcher.wizard.create.abort_confirm"),
                        localizer.T("launcher.wizard.create.abort_short"), localizer.T("launcher.wizard.create.abort_keep"), destructive: true,
                        LauncherWizardWindow.ConfirmationStyle.Abort);
                    await DialogShotAsync(w, dialog, Path.Combine(folder, "220626.png"));
                }
            });
        }

        // For the README: the copy for Windows half written, some seconds of speed on the chart.
        await Run("creating-half", d => d.Create = async (_, progress) =>
        {
            var image = (long)(1.8 * GB);
            progress.Report(new CreatorActionService.CreatorStepProgress(UsbProvisionerClient.MapStage(UsbProvisioningStage.WritingSystemImage),
                CreatorActionService.CreatorStepStatus.Info, UsbProvisionerClient.StageMessageKey(UsbProvisioningStage.WritingSystemImage),
                BytesDone: image, BytesTotal: image));
            await Task.Delay(100);
            progress.Report(new CreatorActionService.CreatorStepProgress(UsbProvisionerClient.MapStage(UsbProvisioningStage.CreatingPrivateStorage),
                CreatorActionService.CreatorStepStatus.Info, UsbProvisionerClient.StageMessageKey(UsbProvisioningStage.CreatingPrivateStorage)));
            await Task.Delay(100);
            // The page shows speed averaged over 20 s and keeps the last 120 samples, so a curve
            // needs a real stick's write from its start: its cache taken fast, then slower and
            // faster stretches as it flushes. One report every 300 ms puts all 36 s on the chart.
            static double MegabytesPerSecond(double seconds) => seconds switch
            {
                < 4 => 80,
                < 14 => 6,
                < 24 => 40,
                < 32 => 5,
                _ => 32
            };

            double copied = 0;
            var random = new Random(7);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var last = 0.0;
            while (clock.Elapsed.TotalSeconds < 36)
            {
                await Task.Delay(300);
                var now = clock.Elapsed.TotalSeconds;
                copied += MegabytesPerSecond(now) * (0.85 + random.NextDouble() * 0.3) * (now - last) * 1024 * 1024;
                last = now;
                progress.Report(new CreatorActionService.CreatorStepProgress(UsbProvisionerClient.MapStage(UsbProvisioningStage.CopyingWindowsImage),
                    CreatorActionService.CreatorStepStatus.Info, UsbProvisionerClient.StageMessageKey(UsbProvisioningStage.CopyingWindowsImage),
                    BytesDone: (long)copied, BytesTotal: image));
            }

            return await new TaskCompletionSource<CreatorActionService.CreateUsbResult>().Task;
        }, async (w, shot) =>
        {
            await AdvanceTo(w, 3);
            _ = w.AdvanceAsync();
            await Pump(35000);
            await shot("creating-half");
        });
        await Run("create-verify", d => d.Create = async (_, progress) =>
        {
            // The copy for Windows being read back: "Checking the write" is the line under way.
            foreach (var (stage, bytesDone, bytesTotal) in new[]
                     {
                         (UsbProvisioningStage.WritingSystemImage, 2 * (long)(1.8 * GB), 2 * (long)(1.8 * GB)),
                         (UsbProvisioningStage.CreatingPrivateStorage, 0L, 0L),
                         (UsbProvisioningStage.CopyingWindowsImage, (long)(1.9 * GB), 2 * (long)(1.8 * GB))
                     })
            {
                progress.Report(new CreatorActionService.CreatorStepProgress(UsbProvisionerClient.MapStage(stage),
                    CreatorActionService.CreatorStepStatus.Info, UsbProvisionerClient.StageMessageKey(stage), BytesDone: bytesDone, BytesTotal: bytesTotal));
                await Task.Delay(120);
            }

            return await new TaskCompletionSource<CreatorActionService.CreateUsbResult>().Task;
        }, async (w, shot) =>
        {
            await AdvanceTo(w, 3);
            _ = w.AdvanceAsync();
            await Pump(1200);
            await shot("create-verify");
        });
        await Run("220631", d => d.Create = async (_, progress) =>
        {
            progress.Report(new CreatorActionService.CreatorStepProgress(CreatorStep.WriteSystemImage, CreatorActionService.CreatorStepStatus.Info,
                UsbProvisionerClient.StageMessageKey(UsbProvisioningStage.WritingSystemImage), BytesDone: 200_000_000, BytesTotal: (long)(1.8 * GB)));
            await Task.Delay(200);
            return new CreatorActionService.CreateUsbResult(false, @"F:\", new CreatorTransaction(CreatorStep.WriteSystemImage), "device gone",
                ErrorMessageKey: "launcher.create.error.device.disappeared");
        }, async (w, shot) =>
        {
            await AdvanceTo(w, 4);
            await shot("220631");
        });
        await Run("220636", _ => { }, async (w, shot) =>
        {
            await AdvanceTo(w, 4);
            await shot("220636");
        });
        await Run("220641", d => d.VirtualizationOff = true, async (w, shot) =>
        {
            await AdvanceTo(w, 4);
            await shot("220641");
        });
        await Run("220647", d => d.Start = (_, _) => new TaskCompletionSource().Task, async (w, shot) =>
        {
            await AdvanceTo(w, 4);
            _ = w.AdvanceAsync();
            await Pump(800);
            await shot("220647");
        });
        await Run("220651", d => d.Start = (_, _) => Task.FromException(new InvalidOperationException("QEMU exited: WHPX: No accelerator found.")), async (w, shot) =>
        {
            await AdvanceTo(w, 4);
            await w.AdvanceAsync();
            await shot("220651");
        });
    }

    private static async Task AdvanceTo(LauncherWizardWindow window, int presses)
    {
        for (var i = 0; i < presses; i++)
        {
            await window.AdvanceAsync();
            await Pump(50);
        }
    }

    private static void Click(Control root, string name)
    {
        var control = root.Controls.Find(name, true).Single();
        typeof(Control).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(control, [EventArgs.Empty]);
    }

    private static async Task Pump(int milliseconds)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            System.Windows.Forms.Application.DoEvents();
            await Task.Delay(15);
        }
    }

    /// <summary>The client area, without the window frame - as the mock-ups were cropped.</summary>
    /// <summary>What the pointer entering or leaving <paramref name="control"/> does, without a pointer.</summary>
    internal static void Hover(Control control, bool inside)
    {
        var method = typeof(Control).GetMethod(inside ? "OnMouseEnter" : "OnMouseLeave",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        method.Invoke(control, [EventArgs.Empty]);
    }

    private static async Task ShotAsync(LauncherWizardWindow window, string path)
    {
        // Long enough for the page cross-fade and the stepper's tick to finish.
        await Pump(700);
        var root = window.Controls.Find("WizardRoot", true).Single();
        using var bitmap = new Bitmap(root.Width, root.Height);
        root.DrawToBitmap(bitmap, new Rectangle(Point.Empty, root.Size));
        bitmap.Save(path, ImageFormat.Png);
        if (Environment.GetEnvironmentVariable("DEXTOR_SCREENSHOTS_WINDOW") == "1")
        {
            // The whole window with its title bar, as a person sees it - for the README.
            SaveWindow(window, Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "-window.png"));
        }

        var lines = new List<string>();
        void Dump(Control control, int depth)
        {
            var at = root.PointToClient(control.PointToScreen(Point.Empty));
            lines.Add($"{new string(' ', depth * 2)}{control.GetType().Name} {control.Name} [{at.X},{at.Y} {control.Width}x{control.Height}] visible={control.Visible} \"{control.Text.Replace(Environment.NewLine, " | ", StringComparison.Ordinal)}\"");
            foreach (Control child in control.Controls) Dump(child, depth + 1);
        }

        Dump(root, 0);
        File.WriteAllLines(Path.ChangeExtension(path, ".txt"), lines);
    }

    /// <summary>
    /// The window as the compositor draws it (title bar included, off screen too), cut to the
    /// visible frame: Windows 11 counts invisible resize borders in the window rectangle.
    /// </summary>
    private static void SaveWindow(Form window, string path)
    {
        GetWindowRect(window.Handle, out var outer);
        if (DwmGetWindowAttribute(window.Handle, DwmwaExtendedFrameBounds, out var frame, System.Runtime.InteropServices.Marshal.SizeOf<NativeRect>()) != 0)
        {
            frame = outer;
        }

        using var full = new Bitmap(outer.Right - outer.Left, outer.Bottom - outer.Top, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(full))
        {
            var dc = g.GetHdc();
            try
            {
                PrintWindow(window.Handle, dc, PwRenderFullContent);
            }
            finally
            {
                g.ReleaseHdc(dc);
            }
        }

        // The visible frame, as wide as the client: the 1 px frame lines at the sides are left out.
        var client = window.RectangleToScreen(window.ClientRectangle);
        var visible = Rectangle.FromLTRB(client.Left - outer.Left, frame.Top - outer.Top, client.Right - outer.Left, frame.Bottom - outer.Top);
        using var cropped = full.Clone(visible, PixelFormat.Format24bppRgb);
        cropped.Save(path, ImageFormat.Png);
    }

    private const uint PwRenderFullContent = 2;
    private const int DwmwaExtendedFrameBounds = 9;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr window, out NativeRect rect);

    [System.Runtime.InteropServices.LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);

    private static async Task DialogShotAsync(LauncherWizardWindow window, LauncherWizardWindow.ConfirmationDialog dialog, string path)
    {
        dialog.CoverWindow(window);
        dialog.Show(window);
        await Pump(300);
        using var full = new Bitmap(dialog.Width, dialog.Height);
        dialog.DrawToBitmap(full, new Rectangle(Point.Empty, dialog.Size));
        var origin = window.PointToScreen(Point.Empty);
        var offset = new Point(origin.X - dialog.Left, origin.Y - dialog.Top);
        using var client = new Bitmap(window.ClientSize.Width, window.ClientSize.Height);
        using (var g = Graphics.FromImage(client))
        {
            g.DrawImage(full, new Rectangle(Point.Empty, client.Size), new Rectangle(offset, client.Size), GraphicsUnit.Pixel);
        }

        client.Save(path, ImageFormat.Png);
        dialog.Hide();
    }

    internal sealed class Dependencies
    {
        internal static LauncherWizardDependencies ForTests() => new Dependencies().Build();

        internal TaskCompletionSource<LauncherWizardEnvironment>? Environment { get; set; }
        internal bool VirtualizationOff { get; set; }
        internal bool ImageReady { get; set; } = true;
        internal Func<CancellationToken, IProgress<LiveImagePreparationProgress>, Task<LiveImagePreparationResult>>? Prepare { get; set; }
        internal IReadOnlyList<UsbDriveSnapshot>? Drives { get; set; }
        internal Func<UsbDriveSnapshot, IProgress<CreatorActionService.CreatorStepProgress>, Task<CreatorActionService.CreateUsbResult>>? Create { get; set; }
        internal Func<string, IProgress<SessionStartProgress>, Task>? Start { get; set; }

        internal LauncherWizardDependencies Build()
        {
            var clean = new SessionFinalizationReport(
                GuestShutdown: GuestShutdownEvidence.ObservedGuestInitiated,
                Escalation: ShutdownEscalation.PowerButton,
                WriterTermination: WriterTerminationResult.Confirmed,
                Flush: HostFlushResult.Succeeded,
                Journal: JournalPersistenceResult.Persisted);
            var usb = new UsbDriveSnapshot(@"F:\", "", "exFAT", 62_062_000_000, 61_955_000_000, true, true,
                new UsbPhysicalIdentity(3, "id", "serial", 62_062_000_000, "USB", "Kingston DataTraveler 3.0", false, false, false));
            // Where the launcher keeps the image (%LOCALAPPDATA%\DexTor\cache), under a made-up
            // user name: the pictures go into the README and must not show a real one.
            const string cache = @"C:\Users\you\AppData\Local\DexTor\cache";
            var image = Path.Combine(cache, "DextorOS_1_1_49.iso");
            const string sha = "54ebec50a6bca2f892b9b999956f2ef6fc5d365a3f5d77977bc6321ca6373b93";
            var report = new PreflightReport(true,
            [
                new PreflightRequirement(PreflightRequirementKind.OperatingSystem, PreflightRequirementState.Ok, "preflight.os.title", "preflight.os.ok",
                    new Dictionary<string, string> { ["product"] = "Windows 11 Pro", ["release"] = "24H2", ["build"] = "26200" }),
                new PreflightRequirement(PreflightRequirementKind.ProcessorArchitecture, PreflightRequirementState.Ok, "preflight.arch.title", "preflight.arch.ok"),
                new PreflightRequirement(PreflightRequirementKind.Memory, PreflightRequirementState.Ok, "preflight.memory.title", "preflight.memory.ok",
                    new Dictionary<string, string> { ["bytes"] = (16 * GB).ToString(System.Globalization.CultureInfo.InvariantCulture) }),
                new PreflightRequirement(PreflightRequirementKind.DiskSpace, PreflightRequirementState.Ok, "preflight.disk.title", "preflight.disk.ok",
                    new Dictionary<string, string> { ["bytes"] = (120 * GB).ToString(System.Globalization.CultureInfo.InvariantCulture), ["drive"] = "C:" }),
                new PreflightRequirement(PreflightRequirementKind.HostVirtualization,
                    VirtualizationOff ? PreflightRequirementState.Warning : PreflightRequirementState.Ok, "preflight.virtualization.title", "preflight.virtualization.ok")
            ]);
            return new LauncherWizardDependencies
            {
                RefreshEnvironment = () => Environment?.Task ?? Task.FromResult(new LauncherWizardEnvironment(report, new LauncherContext { IsWhpxEnabled = !VirtualizationOff })),
                PreparePc = () => Task.FromResult(new LauncherInlineActionResult(true, "Ready", "Restart")),
                RestartWindows = () => true,
                InspectImage = (_, _) => Task.FromResult(new LiveImageCacheInspectionResult(true, ImageReady, cache,"https://dextoros.com/public/1.1.49/DextorOS_1_1_49.iso",
                    image, ImageReady ? sha : null, (long)(1.8 * GB), SigningKey: ImageReady ? "DexTor OS Release · " + DexTor.Release.ImageSigningKey.Release.ShortFingerprint : null)),
                PrepareImage = Prepare ?? ((_, _) => Task.FromResult(new LiveImagePreparationResult(true, null, image, sha, (long)(1.8 * GB), SigningKey: "DexTor OS Release · " + DexTor.Release.ImageSigningKey.Release.ShortFingerprint))),
                InspectUsbDrives = _ => Task.FromResult(Drives ?? [usb]),
                HasEnoughSpace = (_, _) => true,
                ConfirmErase = _ => true,
                // As in the launcher, so "Stop writing" is live while the stick is written.
                CancelCreation = () => false,
                CreateUsb = Create ?? ((drive, _) => Task.FromResult(new CreatorActionService.CreateUsbResult(true, drive.RootPath, new CreatorTransaction(CreatorStep.Complete)))),
                VerifyDexTorUsb = (_, _, _) => Task.FromResult(new DexTorUsbReadinessResult(false)),
                StartDexTor = Start ?? ((_, _) => Task.CompletedTask),
                StopDexTor = _ => Task.FromResult(clean),
                EjectDexTor = (_, _) => Task.FromResult(clean),
                EmergencyStopDexTor = () => Task.CompletedTask,
                IsActiveUsbAvailable = _ => true,
                ShowEmergencyNotification = (_, _) => Task.CompletedTask,
                GetSessionState = () => SessionState.Running,
                GetSessionError = () => null
            };
        }
    }
}
