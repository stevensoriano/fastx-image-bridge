using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using FastXImageBridge.Clipboard;
using FastXImageBridge.Core;
using FastXImageBridge.Imaging;
using FastXImageBridge.Protocol;

namespace FastXImageBridge.SelfTests;

internal static class ClipboardTests
{
    internal static async Task DebouncerCoalescesSignalsAndStopsAfterDisposeAsync()
    {
        await RunOnStaAsync(async () =>
        {
            int callbackCount = 0;
            var debouncer = new ClipboardDebouncer(() => callbackCount++);

            for (int signal = 0; signal < 10; signal++)
            {
                debouncer.Signal();
                await Task.Delay(4);
            }

            await Task.Delay(160);
            AssertEx.Equal(1, callbackCount);

            debouncer.Signal();
            await Task.Delay(160);
            AssertEx.Equal(2, callbackCount);

            debouncer.Signal();
            debouncer.Dispose();
            await Task.Delay(160);
            AssertEx.Equal(2, callbackCount);
        });
    }

    internal static async Task ReadRejectsDimensionsBeforeEncodingAsync()
    {
        await RunOnStaAsync(async () =>
        {
            int staThreadId = Environment.CurrentManagedThreadId;
            bool encoderCalled = false;
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () =>
                {
                    AssertEx.Equal(staThreadId, Environment.CurrentManagedThreadId);
                    return new Bitmap(ClipboardService.MaxDimension + 1, 1);
                },
                (_, _) => encoderCalled = true,
                _ => throw new InvalidOperationException("The write adapter must not be called."),
                (_, _) => Task.CompletedTask);

            ClipboardReadResult result = await Task.Run(service.TryReadImageAsync);

            var skipped = result as ClipboardReadResult.Skipped
                ?? throw new InvalidOperationException("An oversized source image was not skipped.");
            AssertEx.Equal(ClipboardReadFailure.TooLarge, skipped.Failure);
            AssertEx.Equal(false, encoderCalled);
        });
    }

    internal static async Task ReadRejectsEncodedImagesAboveLimitAsync()
    {
        await RunOnStaAsync(async () =>
        {
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () => MakePatternBitmap(4, 3),
                (_, destination) => destination.SetLength(ClipboardService.MaxImageBytes + 1L),
                _ => throw new InvalidOperationException("The write adapter must not be called."),
                (_, _) => Task.CompletedTask);

            ClipboardReadResult result = await service.TryReadImageAsync();

            var skipped = result as ClipboardReadResult.Skipped
                ?? throw new InvalidOperationException("An oversized encoded image was not skipped.");
            AssertEx.Equal(ClipboardReadFailure.TooLarge, skipped.Failure);
        });
    }

    internal static async Task ReadProducesBoundedOutgoingImageOnStaAsync()
    {
        await RunOnStaAsync(async () =>
        {
            int staThreadId = Environment.CurrentManagedThreadId;
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () =>
                {
                    AssertEx.Equal(staThreadId, Environment.CurrentManagedThreadId);
                    return MakePatternBitmap(8, 6);
                },
                (image, destination) => image.Save(destination, ImageFormat.Png),
                _ => throw new InvalidOperationException("The write adapter must not be called."),
                (_, _) => Task.CompletedTask);

            ClipboardReadResult result = await service.TryReadImageAsync();

            OutgoingImage outgoing = (result as ClipboardReadResult.Ready)?.Image
                ?? throw new InvalidOperationException("A valid image was not made ready.");
            AssertEx.SequenceEqual(SHA256.HashData(outgoing.PngBytes), outgoing.PayloadDigest);
            using var decoded = new Bitmap(new MemoryStream(outgoing.PngBytes, writable: false));
            AssertEx.SequenceEqual(CanonicalImageHasher.Compute(decoded), outgoing.ContentFingerprint);
        });
    }

    internal static async Task SetValidatesIhdrBeforeChangingClipboardAsync()
    {
        await RunOnStaAsync(async () =>
        {
            bool setterCalled = false;
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () => null,
                (_, _) => throw new InvalidOperationException("The encoder must not be called."),
                _ => setterCalled = true,
                (_, _) => Task.CompletedTask);
            byte[] oversized = ProtocolTests.MinimalPng(ClipboardService.MaxDimension + 1, 1);

            await AssertEx.ThrowsAsync<BridgeProtocolException>(
                () => service.SetImageAsync(
                    new ImageFrame(oversized, SHA256.HashData(oversized)),
                    CancellationToken.None));

            AssertEx.Equal(false, setterCalled);
        });
    }

    internal static async Task SetFlattensTransparencyBeforeChangingClipboardAsync()
    {
        await RunOnStaAsync(async () =>
        {
            byte[]? written = null;
            byte[]? roundTripped = null;
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () => null,
                (_, _) => throw new InvalidOperationException("The encoder must not be called."),
                image =>
                {
                    var bitmap = (Bitmap)image;
                    written = CanonicalImageHasher.Compute(bitmap);
                    IntPtr handle = bitmap.GetHbitmap();
                    try
                    {
                        using Bitmap clipboardFormat = Image.FromHbitmap(handle);
                        roundTripped = CanonicalImageHasher.Compute(clipboardFormat);
                    }
                    finally
                    {
                        _ = DeleteObject(handle);
                    }
                },
                (_, _) => Task.CompletedTask);
            using var transparent = new Bitmap(3, 2, PixelFormat.Format32bppArgb);
            transparent.SetPixel(1, 0, Color.FromArgb(128, 0x20, 0x40, 0x60));
            byte[] png = EncodeBitmap(transparent);

            await service.SetImageAsync(
                new ImageFrame(png, SHA256.HashData(png)),
                CancellationToken.None);

            AssertEx.SequenceEqual(written!, roundTripped!);
        });
    }

    internal static async Task SetRetriesClipboardBusyWithExactDelaysAsync()
    {
        await RunOnStaAsync(async () =>
        {
            int staThreadId = Environment.CurrentManagedThreadId;
            int attempts = 0;
            var delays = new List<int>();
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () => null,
                (_, _) => throw new InvalidOperationException("The encoder must not be called."),
                _ =>
                {
                    AssertEx.Equal(staThreadId, Environment.CurrentManagedThreadId);
                    if (++attempts <= 5)
                    {
                        throw new ExternalException("Synthetic clipboard-busy response.");
                    }
                },
                (delay, _) =>
                {
                    AssertEx.Equal(staThreadId, Environment.CurrentManagedThreadId);
                    delays.Add(checked((int)delay.TotalMilliseconds));
                    return Task.CompletedTask;
                });
            byte[] png = EncodeBitmap(MakePatternBitmap(3, 2));

            ClipboardWriteResult result = await service.SetImageAsync(
                new ImageFrame(png, SHA256.HashData(png)),
                CancellationToken.None);

            if (result is not ClipboardWriteResult.Written)
            {
                throw new InvalidOperationException("A successful clipboard write was not reported as written.");
            }

            AssertEx.Equal(6, attempts);
            AssertEx.Equal("50,100,200,400,800", string.Join(',', delays));
        });
    }

    internal static async Task SetReportsBusyAfterExactRetryExhaustionAsync()
    {
        await RunOnStaAsync(async () =>
        {
            int attempts = 0;
            var delays = new List<int>();
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () => null,
                (_, _) => throw new InvalidOperationException("The encoder must not be called."),
                _ =>
                {
                    attempts++;
                    throw new ExternalException("Synthetic clipboard-busy response.");
                },
                (delay, _) =>
                {
                    delays.Add(checked((int)delay.TotalMilliseconds));
                    return Task.CompletedTask;
                });
            byte[] png = EncodeBitmap(MakePatternBitmap(3, 2));

            ClipboardWriteResult result = await service.SetImageAsync(
                new ImageFrame(png, SHA256.HashData(png)),
                CancellationToken.None);

            var skipped = result as ClipboardWriteResult.Skipped
                ?? throw new InvalidOperationException("Retry exhaustion was not reported as a structured skip.");
            AssertEx.Equal(ClipboardWriteFailure.Busy, skipped.Failure);
            AssertEx.Equal(6, attempts);
            AssertEx.Equal("50,100,200,400,800", string.Join(',', delays));
        });
    }

    internal static async Task WriteAttemptHooksArmAndDisarmWithoutYieldingAsync()
    {
        await RunOnStaAsync(async () =>
        {
            int attempts = 0;
            var order = new List<string>();
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () => null,
                (_, _) => throw new InvalidOperationException("The encoder must not be called."),
                _ =>
                {
                    order.Add($"set-{++attempts}");
                    if (attempts == 1)
                    {
                        throw new ExternalException("Synthetic clipboard busy.");
                    }
                },
                (_, _) => Task.CompletedTask);
            byte[] png = EncodeBitmap(MakePatternBitmap(3, 2));
            byte[] fingerprint = CanonicalFingerprint(png);

            ClipboardWriteResult result = await service.SetImageAsync(
                new ImageFrame(png, SHA256.HashData(png)),
                fingerprint,
                _ => order.Add($"arm-{attempts + 1}"),
                _ => order.Add($"disarm-{attempts}"),
                (attempt, delay) => order.Add($"retry-{attempt}-{delay.TotalMilliseconds:0}"),
                CancellationToken.None);

            AssertEx.Equal(true, result is ClipboardWriteResult.Written);
            AssertEx.Equal(
                "arm-1,set-1,disarm-1,retry-0-50,arm-2,set-2",
                string.Join(',', order));
        });
    }

    internal static async Task ReadFailuresUseClosedReasonsAsync()
    {
        await RunOnStaAsync(async () =>
        {
            var service = new ClipboardService(
                SynchronizationContext.Current!,
                () => MakePatternBitmap(2, 2),
                (_, _) => throw new ArgumentException("Synthetic invalid image."),
                _ => throw new InvalidOperationException("The write adapter must not be called."),
                (_, _) => Task.CompletedTask);

            ClipboardReadResult result = await service.TryReadImageAsync();
            var skipped = result as ClipboardReadResult.Skipped
                ?? throw new InvalidOperationException("The invalid image was not skipped.");

            AssertEx.Equal(ClipboardReadFailure.InvalidImage, skipped.Failure);
        });
    }

    internal static void CanonicalHashMatchesAcrossDifferentPngEncodings()
    {
        using Bitmap a = MakePatternBitmap(32, 24);
        using Bitmap b = RoundTripWithDifferentPngEncoding(a);

        AssertEx.SequenceEqual(CanonicalImageHasher.Compute(a), CanonicalImageHasher.Compute(b));
    }

    internal static void CanonicalHashIncludesDimensionsAndBgraPixels()
    {
        using var bitmap = new Bitmap(2, 1, PixelFormat.Format32bppArgb);
        bitmap.SetPixel(0, 0, Color.FromArgb(255, 0x11, 0x22, 0x33));
        bitmap.SetPixel(1, 0, Color.FromArgb(255, 0x44, 0x55, 0x66));
        byte[] canonicalBytes =
        [
            0x00, 0x00, 0x00, 0x02,
            0x00, 0x00, 0x00, 0x01,
            0x33, 0x22, 0x11, 0xff,
            0x66, 0x55, 0x44, 0xff,
        ];

        AssertEx.SequenceEqual(SHA256.HashData(canonicalBytes), CanonicalImageHasher.Compute(bitmap));
    }

    internal static Bitmap MakePatternBitmap(int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bitmap.SetPixel(
                    x,
                    y,
                    Color.FromArgb(
                        255,
                        (x * 17 + y * 3) & 0xff,
                        (x * 5 + y * 19) & 0xff,
                        (x * 11 + y * 7) & 0xff));
            }
        }

        return bitmap;
    }

    internal static Bitmap RoundTripWithDifferentPngEncoding(Bitmap source)
    {
        byte[] rgbaRows = ReadRgbaRows(source);
        byte[] png = EncodePng(source.Width, source.Height, rgbaRows);

        using var stream = new MemoryStream(png, writable: false);
        using var decoded = new Bitmap(stream);
        return new Bitmap(decoded);
    }

    internal static int RunClipboardSmoke()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            Console.Error.WriteLine("clipboard-smoke failed: ApartmentState");
            return 1;
        }

        using var synchronizationContext = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(synchronizationContext);
        using var applicationContext = new ApplicationContext();
        using Bitmap pattern = MakePatternBitmap(64, 48);
        byte[] expectedHash = CanonicalImageHasher.Compute(pattern);
        using var monitor = new ClipboardMonitorWindow();
        var service = new ClipboardService(synchronizationContext);
        int callbackCount = 0;
        ClipboardReadResult? readResult = null;
        Exception? failure = null;

        using var settleTimer = new System.Windows.Forms.Timer { Interval = 250 };
        using var timeoutTimer = new System.Windows.Forms.Timer { Interval = 5_000 };
        using var startTimer = new System.Windows.Forms.Timer { Interval = 1 };
        using var debouncer = new ClipboardDebouncer(async () =>
        {
            callbackCount++;
            try
            {
                readResult = await service.TryReadImageAsync();
                settleTimer.Stop();
                settleTimer.Start();
            }
            catch (Exception exception)
            {
                failure = exception;
                applicationContext.ExitThread();
            }
        });

        monitor.ClipboardChanged += (_, _) => debouncer.Signal();
        settleTimer.Tick += (_, _) =>
        {
            settleTimer.Stop();
            if (callbackCount != 1)
            {
                failure = new InvalidOperationException("UnexpectedEventCount");
            }
            else if (readResult is not ClipboardReadResult.Ready ready)
            {
                failure = new InvalidOperationException("ImageNotReady");
            }
            else if (!expectedHash.AsSpan().SequenceEqual(ready.Image.ContentFingerprint))
            {
                failure = new InvalidOperationException("HashMismatch");
            }

            applicationContext.ExitThread();
        };
        timeoutTimer.Tick += (_, _) =>
        {
            timeoutTimer.Stop();
            failure = new TimeoutException("ListenerTimeout");
            applicationContext.ExitThread();
        };
        startTimer.Tick += (_, _) =>
        {
            startTimer.Stop();
            System.Windows.Forms.Clipboard.SetImage(pattern);
        };

        timeoutTimer.Start();
        startTimer.Start();
        Application.Run(applicationContext);

        if (failure is not null)
        {
            Console.Error.WriteLine($"clipboard-smoke failed: {failure.GetType().Name}");
            return 1;
        }

        Console.WriteLine($"64x48 hash={Convert.ToHexString(expectedHash.AsSpan(0, 6)).ToLowerInvariant()}");
        return 0;
    }

    private static byte[] EncodeBitmap(Bitmap bitmap)
    {
        using (bitmap)
        using (var stream = new MemoryStream())
        {
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
    }

    internal static Task RunOnStaAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var synchronizationContext = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(synchronizationContext);
            using var applicationContext = new ApplicationContext();
            synchronizationContext.Post(async _ =>
            {
                try
                {
                    await action();
                    completion.SetResult();
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
                finally
                {
                    applicationContext.ExitThread();
                }
            }, null);

            Application.Run(applicationContext);
        })
        {
            IsBackground = true,
            Name = "FastXImageBridge.SelfTests.STA",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static byte[] CanonicalFingerprint(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        using var bitmap = new Bitmap(stream);
        return CanonicalImageHasher.Compute(bitmap);
    }

    private static byte[] ReadRgbaRows(Bitmap source)
    {
        byte[] rows = new byte[checked((source.Width * 4 + 1) * source.Height)];
        int offset = 0;
        for (int y = 0; y < source.Height; y++)
        {
            rows[offset++] = 0;
            for (int x = 0; x < source.Width; x++)
            {
                Color pixel = source.GetPixel(x, y);
                rows[offset++] = pixel.R;
                rows[offset++] = pixel.G;
                rows[offset++] = pixel.B;
                rows[offset++] = pixel.A;
            }
        }

        return rows;
    }

    private static byte[] EncodePng(int width, int height, byte[] rgbaRows)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "tEXt", "encoder\0self-test"u8);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.NoCompression, leaveOpen: true))
        {
            zlib.Write(rgbaRows);
        }

        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", ReadOnlySpan<byte>.Empty);
        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, string name, ReadOnlySpan<byte> data)
    {
        byte[] type = Encoding.ASCII.GetBytes(name);
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(value, data.Length);
        stream.Write(value);
        stream.Write(type);
        stream.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(value, ComputeCrc(type, data));
        stream.Write(value);
    }

    private static uint ComputeCrc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in type)
        {
            crc = UpdateCrc(crc, value);
        }

        foreach (byte value in data)
        {
            crc = UpdateCrc(crc, value);
        }

        return crc ^ uint.MaxValue;
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (int bit = 0; bit < 8; bit++)
        {
            crc = (crc & 1) != 0
                ? (crc >> 1) ^ 0xedb88320u
                : crc >> 1;
        }

        return crc;
    }

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
