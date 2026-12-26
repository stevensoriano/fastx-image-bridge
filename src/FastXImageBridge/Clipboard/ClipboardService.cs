using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FastXImageBridge.Core;
using FastXImageBridge.Imaging;
using FastXImageBridge.Protocol;

namespace FastXImageBridge.Clipboard;

internal abstract record ClipboardReadResult
{
    internal sealed record NoImage : ClipboardReadResult;

    internal sealed record Ready(OutgoingImage Image) : ClipboardReadResult;

    internal sealed record Skipped(ClipboardReadFailure Failure) : ClipboardReadResult;
}

internal enum ClipboardReadFailure
{
    TooLarge,
    InvalidImage,
    ResourceLimit,
}

internal enum ClipboardWriteFailure
{
    Busy,
}

internal abstract record ClipboardWriteResult
{
    internal sealed record Written : ClipboardWriteResult;

    internal sealed record Skipped(ClipboardWriteFailure Failure) : ClipboardWriteResult;
}

internal delegate Task<ClipboardWriteResult> RemoteClipboardWrite(
    ImageFrame frame,
    byte[] contentFingerprint,
    Action<byte[]> beforeAttempt,
    Action<byte[]> attemptFailed,
    Action<int, TimeSpan> retrying,
    CancellationToken cancellationToken);

internal sealed class ImageTooLargeException : Exception
{
    internal ImageTooLargeException()
        : base("The image exceeds a clipboard safety limit.")
    {
    }
}

internal sealed class ClipboardService
{
    internal const int MaxImageBytes = 52_428_800;
    internal const int MaxDimension = 16_384;
    internal const long MaxPixels = 100_000_000;

    private static readonly TimeSpan[] ClipboardRetryDelays =
    [
        TimeSpan.FromMilliseconds(50),
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(800),
    ];

    private readonly SynchronizationContext staContext;
    private readonly Func<Image?> getClipboardImage;
    private readonly Action<Image, Stream> encodeImage;
    private readonly Action<Image> setClipboardImage;
    private readonly Func<TimeSpan, CancellationToken, Task> delayAsync;

    internal ClipboardService()
        : this(
            SynchronizationContext.Current
                ?? throw new InvalidOperationException("An STA synchronization context is required."))
    {
    }

    internal ClipboardService(SynchronizationContext staContext)
        : this(
            staContext,
            GetClipboardImage,
            static (image, destination) => image.Save(destination, ImageFormat.Png),
            static image => System.Windows.Forms.Clipboard.SetImage(image),
            Task.Delay)
    {
    }

    internal ClipboardService(
        SynchronizationContext staContext,
        Func<Image?> getClipboardImage,
        Action<Image, Stream> encodeImage,
        Action<Image> setClipboardImage,
        Func<TimeSpan, CancellationToken, Task> delayAsync)
    {
        ArgumentNullException.ThrowIfNull(staContext);
        ArgumentNullException.ThrowIfNull(getClipboardImage);
        ArgumentNullException.ThrowIfNull(encodeImage);
        ArgumentNullException.ThrowIfNull(setClipboardImage);
        ArgumentNullException.ThrowIfNull(delayAsync);
        EnsureStaThread();

        this.staContext = staContext;
        this.getClipboardImage = getClipboardImage;
        this.encodeImage = encodeImage;
        this.setClipboardImage = setClipboardImage;
        this.delayAsync = delayAsync;
    }

    internal Task<ClipboardReadResult> TryReadImageAsync()
    {
        return InvokeAsync(ReadImage);
    }

    internal Task<ClipboardWriteResult> SetImageAsync(
        ImageFrame frame,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return SetImageAsync(
            frame,
            [],
            static _ => { },
            static _ => { },
            static (_, _) => { },
            cancellationToken);
    }

    internal Task<ClipboardWriteResult> SetImageAsync(
        ImageFrame frame,
        byte[] contentFingerprint,
        Action<byte[]> beforeAttempt,
        Action<byte[]> attemptFailed,
        Action<int, TimeSpan> retrying,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(contentFingerprint);
        ArgumentNullException.ThrowIfNull(beforeAttempt);
        ArgumentNullException.ThrowIfNull(attemptFailed);
        ArgumentNullException.ThrowIfNull(retrying);
        return InvokeAsync<ClipboardWriteResult>(
            () => SetImageOnStaAsync(
                frame,
                contentFingerprint,
                beforeAttempt,
                attemptFailed,
                retrying,
                cancellationToken));
    }

    private static Image? GetClipboardImage()
    {
        return System.Windows.Forms.Clipboard.ContainsImage()
            ? System.Windows.Forms.Clipboard.GetImage()
            : null;
    }

    private ClipboardReadResult ReadImage()
    {
        EnsureStaThread();
        try
        {
            using Image? clipboardImage = getClipboardImage();
            if (clipboardImage is null)
            {
                return new ClipboardReadResult.NoImage();
            }

            ValidateDimensions(clipboardImage.Width, clipboardImage.Height);
            using var clone = new Bitmap(clipboardImage);
            ValidateDimensions(clone.Width, clone.Height);
            byte[] contentFingerprint = CanonicalImageHasher.Compute(clone);

            using var encoded = new BoundedMemoryStream(MaxImageBytes);
            try
            {
                encodeImage(clone, encoded);
            }
            catch (ExternalException) when (encoded.LimitExceeded)
            {
                throw new ImageTooLargeException();
            }

            byte[] png = encoded.ToArray();
            if (png.Length == 0)
            {
                return new ClipboardReadResult.Skipped(ClipboardReadFailure.InvalidImage);
            }

            return new ClipboardReadResult.Ready(
                new OutgoingImage(png, SHA256.HashData(png), contentFingerprint));
        }
        catch (ImageTooLargeException)
        {
            return new ClipboardReadResult.Skipped(ClipboardReadFailure.TooLarge);
        }
        catch (ArgumentException)
        {
            return new ClipboardReadResult.Skipped(ClipboardReadFailure.InvalidImage);
        }
        catch (ExternalException)
        {
            return new ClipboardReadResult.Skipped(ClipboardReadFailure.InvalidImage);
        }
        catch (OutOfMemoryException)
        {
            return new ClipboardReadResult.Skipped(ClipboardReadFailure.ResourceLimit);
        }
    }

    private async Task<ClipboardWriteResult> SetImageOnStaAsync(
        ImageFrame frame,
        byte[] contentFingerprint,
        Action<byte[]> beforeAttempt,
        Action<byte[]> attemptFailed,
        Action<int, TimeSpan> retrying,
        CancellationToken cancellationToken)
    {
        EnsureStaThread();
        cancellationToken.ThrowIfCancellationRequested();
        if (frame.PngBytes.Length > MaxImageBytes)
        {
            throw new ImageTooLargeException();
        }

        PngInspector.Validate(frame.PngBytes, MaxDimension, MaxDimension, MaxPixels);
        using var source = new MemoryStream(frame.PngBytes, writable: false);
        using Image decoded = Image.FromStream(
            source,
            useEmbeddedColorManagement: false,
            validateImageData: true);
        using Bitmap clone = OpaqueBitmap.Create(decoded);
        ValidateDimensions(clone.Width, clone.Height);

        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            beforeAttempt(contentFingerprint);
            try
            {
                setClipboardImage(clone);
                return new ClipboardWriteResult.Written();
            }
            catch (ExternalException)
            {
                attemptFailed(contentFingerprint);
                if (attempt >= ClipboardRetryDelays.Length)
                {
                    return new ClipboardWriteResult.Skipped(ClipboardWriteFailure.Busy);
                }

                TimeSpan retryDelay = ClipboardRetryDelays[attempt];
                retrying(attempt, retryDelay);
                await delayAsync(retryDelay, cancellationToken);
                EnsureStaThread();
            }
            catch
            {
                attemptFailed(contentFingerprint);
                throw;
            }
        }
    }

    private static void ValidateDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0 ||
            width > MaxDimension || height > MaxDimension ||
            (long)width * height > MaxPixels)
        {
            throw new ImageTooLargeException();
        }
    }

    private Task<T> InvokeAsync<T>(Func<T> operation)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        staContext.Post(_ =>
        {
            try
            {
                completion.SetResult(operation());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }, null);
        return completion.Task;
    }

    private Task<T> InvokeAsync<T>(Func<Task<T>> operation)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        staContext.Post(async _ =>
        {
            try
            {
                completion.SetResult(await operation());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }, null);
        return completion.Task;
    }

    private static void EnsureStaThread()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException("Clipboard operations require an STA thread.");
        }
    }

    private sealed class BoundedMemoryStream : Stream
    {
        private readonly MemoryStream inner = new();
        private readonly long maxLength;

        internal BoundedMemoryStream(long maxLength)
        {
            this.maxLength = maxLength;
        }

        internal bool LimitExceeded { get; private set; }

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set
            {
                EnsureWithinLimit(value);
                inner.Position = value;
            }
        }

        internal byte[] ToArray()
        {
            return inner.ToArray();
        }

        public override void Flush()
        {
            inner.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return inner.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            return inner.Read(buffer);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long basis = origin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => Position,
                SeekOrigin.End => Length,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            long destination = checked(basis + offset);
            EnsureWithinLimit(destination);
            return inner.Seek(offset, origin);
        }

        public override void SetLength(long value)
        {
            EnsureWithinLimit(value);
            inner.SetLength(value);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            EnsureWriteFits(count);
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureWriteFits(buffer.Length);
            inner.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            EnsureWriteFits(1);
            inner.WriteByte(value);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private void EnsureWriteFits(int count)
        {
            long endPosition;
            try
            {
                endPosition = checked(Position + count);
            }
            catch (OverflowException)
            {
                ThrowLimitExceeded();
                return;
            }

            EnsureWithinLimit(endPosition);
        }

        private void EnsureWithinLimit(long value)
        {
            if (value < 0)
            {
                throw new IOException("An attempt was made to move before the beginning of the stream.");
            }

            if (value > maxLength)
            {
                ThrowLimitExceeded();
            }
        }

        private void ThrowLimitExceeded()
        {
            LimitExceeded = true;
            throw new ImageTooLargeException();
        }
    }
}
