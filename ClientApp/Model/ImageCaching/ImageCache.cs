using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Emgu.CV.CvEnum;
using Emgu.CV;
using TCore.Pipeline;
using Thetacat.Logging;
using Thetacat.Model.Client;
using Thetacat.Types;
using Path = System.IO.Path;
using System.Security.Cryptography;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Point = System.Windows.Point;

namespace Thetacat.Model.ImageCaching;

/*----------------------------------------------------------------------------
    %%Class: PreviewImageCache
    %%Qualified: Thetacat.Model.PreviewImageCache

    This caches images for the explorer windows.

    If an item exists in this cache, then it either has a cache image already
    (because of a previous cache item create), or it is queued in the
    background to create the image.

    conversely, if there is no entry in the cache, then there is no queued
    create (or at least, don't worry about any orphaned queued creates...its
    rare -- only when you queue the create and (currently NYI) the cache item
    is expired.
----------------------------------------------------------------------------*/
public class ImageCache
{
    public enum Target
    {
        First,
        Preview = First,
        FullFidelity,
        HighFidelity,
        Triage,
        Last = Triage
    }

    public ConcurrentDictionary<Guid, ImageCacheItem> Items = new ConcurrentDictionary<Guid, ImageCacheItem>();

    private readonly ProducerConsumer<ImageLoaderWork>? m_imageLoaderPipeline;

//    private const int s_picturePreviewWidth = 512;
    private const int s_picturePreviewWidth = 260;
    private const int s_pictureHighFidelityWidth = 3192;
    private const int s_pictureTriageWidth = 1024;

    private bool m_favorDerivativePathOverImageCache = false;

    private Target m_target = Target.Preview;

    public event EventHandler<ImageCacheUpdateEventArgs>? ImageCacheUpdated;

    double GetScaleFactorForTarget(int? originalWidth, double aspectRatio, Target target)
    {
        if (target == Target.FullFidelity || originalWidth == null)
            return 1.0;

        return (double)Math.Min(GetWidthForTargetType(target), (int)Math.Floor(aspectRatio * GetWidthForTargetType(target))) / originalWidth.Value;
    }

    double GetScaleFactorForTarget(int? originalWidth, double aspectRatio)
    {
        return GetScaleFactorForTarget(originalWidth, aspectRatio, m_target);
    }

    double[] GetAllScaleFactorsForTarget(int? originalWidth, double aspectRatio)
    {
        if (m_target == Target.FullFidelity || originalWidth == null)
            return [1.0];

        List<double> factors = new();

        factors.Add(GetScaleFactorForTarget(originalWidth, aspectRatio, m_target));

        // now add the others so we opportunistically create those derivatives as well
        for (Target target = Target.First; target <= Target.Last; target++)
        {
            if (target != m_target && target != Target.FullFidelity)
            {
                factors.Add(GetScaleFactorForTarget(originalWidth, aspectRatio, target));
            }
        }

        return factors.ToArray();
    }

    double GetScaleFactorForTarget(ImageLoaderWork item, Target target)
    {
        return GetScaleFactorForTarget(item.OriginalWidth, item.AspectRatio, target);
    }

    double GetScaleFactorForTarget(ImageLoaderWork item)
    {
        return GetScaleFactorForTarget(item.OriginalWidth, item.AspectRatio);
    }

    int GetWidthForTargetType(Target target)
    {
        if (target == Target.FullFidelity)
            return s_picturePreviewWidth;
        if (target == Target.HighFidelity)
            return s_pictureHighFidelityWidth;
        if (target == Target.Triage)
            return s_pictureTriageWidth;

        return s_picturePreviewWidth;
    }

    int GetWidthForTargetType()
    {
        if (m_target == Target.FullFidelity)
            return s_picturePreviewWidth;
        if (m_target == Target.HighFidelity)
            return s_pictureHighFidelityWidth;
        if (m_target == Target.Triage)
            return s_pictureTriageWidth;

        return s_picturePreviewWidth;
    }

    public ImageCache(Target target = Target.Preview, bool favorDerivativePathOverImageCache = false)
    {
        m_favorDerivativePathOverImageCache = favorDerivativePathOverImageCache;

        // don't start the pipeline thread if we're under a unit test.
        if (!MainApp.MainWindow.InUnitTest)
        {
            // this will start the thread which will just wait for work to do...
            m_imageLoaderPipeline = new ProducerConsumer<ImageLoaderWork>(5, DoImageLoaderWork, 5);
            m_imageLoaderPipeline.Start();
        }

        m_target = target;
    }

    public void Close()
    {
        m_imageLoaderPipeline?.Stop();
    }

    public void Purge()
    {
        foreach (Guid item in Items.Keys)
        {
            if (Items.TryGetValue(item, out ImageCacheItem? cacheItem))
            {
                if (cacheItem.IsLoadQueued)
                    continue;

                cacheItem.Image = null;

                Items.TryRemove(item, out ImageCacheItem? _);
            }
        }
    }

    public ImageCacheItem QueuePurgeAndReloadToCache(MediaItem mediaItem, string md5, ImageCacheItem existing)
    {
        if (existing.IsLoadQueued || existing.Image == null)
        {
            App.LogForApp(EventType.Critical, $"trying to purge and reload an item that isn't loaded {existing.MediaId}");
            return existing;
        }

        existing.Image = null;
        existing.ImageInternal = null;

        existing.IsLoadQueued = true;
        m_imageLoaderPipeline?.Producer.QueueRecordFirst(new ImageLoaderWork(mediaItem, md5, existing));
        return existing;
    }

    /*----------------------------------------------------------------------------
        %%Function: TryQueueBackgroundLoadToCache
        %%Qualified: Thetacat.Model.ImageCaching.ImageCache.TryQueueBackgroundLoadToCache

        this will get called always to get an image item, without checking first
        to see if we already have the item cached. we can do this because the
        happy path through this will just return the existing (completed) cached
        item.  The only inefficiency is we create an ImageCacheItem and throw
        it away if we are already done.

        if the item is not already loaded or queued to be loaded, then we will
        push a new ImageLoaderWork onto the background thread to load it
    ----------------------------------------------------------------------------*/
    public ImageCacheItem TryQueueBackgroundLoadToCache(
        MediaItem mediaItem, string md5, string localPath, Derivatives.OnDerivativeWorkCompleteDelegate? onDerivativeWorkComplete)
    {
        ImageCacheItem item = new ImageCacheItem(mediaItem.ID, localPath);
        App.LogForAsync(EventType.Verbose, $"queuing item {item.MediaId}");

        // check to see if the item already exists (TryAdd will return false)
        if (!Items.TryAdd(mediaItem.ID, item))
        {
            // make sure we can get the item we just got told already existed
            if (!Items.TryGetValue(mediaItem.ID, out ImageCacheItem? existingItem))
            {
                throw new CatExceptionInternalFailure("Couldn't add the cache image item but then couldn't retrieve it. wicked race conditions?");
                //return item;
            }

            // the existing item might only be queued for loading -- accelerate the load and then return
            // what we have (which is probably, but not guaranteed to be, null)
            if (existingItem.IsLoadQueued)
            {
                if (existingItem.IsLoadQueued)
                {
                    // accelearate the item...
                    m_imageLoaderPipeline?.Producer.Accelerate(mediaItem.ID);
                }

                return existingItem;
            }

            // we could have combined this with the existing condition, but this is more clear
            // return the existing item if we're already done
            if (existingItem.Image != null)
                return existingItem;

            item = existingItem;
        }

        item.IsLoadQueued = true;
        m_imageLoaderPipeline?.Producer.QueueRecordFirst(new ImageLoaderWork(mediaItem, md5, item, false, onDerivativeWorkComplete));
        return item;
    }

    public ImageCacheItem? GetAnyExistingItem(Guid key)
    {
        Items.TryGetValue(key, out ImageCacheItem? item);
        return item;
    }

    private void TriggerImageCacheUpdatedEvent(Guid mediaId)
    {
        if (ImageCacheUpdated != null)
            ImageCacheUpdated(this, new ImageCacheUpdateEventArgs() { MediaId = mediaId });
    }

    public void ForceImageNotNullForTest(Guid mediaId)
    {
        if (Items.TryGetValue(mediaId, out ImageCacheItem? item))
        {
            item.ImageInternal = new BitmapImage();
        }
    }

    public void ResetImageForKey(Guid mediaId)
    {
        if (Items.TryGetValue(mediaId, out ImageCacheItem? item))
        {
            bool fNeedTrigger = item.Image != null;

            item.Image = null;
            item.IsLoadQueued = false;
            if (fNeedTrigger)
                TriggerImageCacheUpdatedEvent(mediaId);
        }
    }

#region Image Loading/Threading

    public static readonly HashSet<string> SkipExtensions =
        new HashSet<string>()
        {
            ".mov", ".mp4"
        };

    public static readonly HashSet<string> ComingSoonExtensions =
        new HashSet<string>()
        {
            ".psd" // , ".jp2"
        };

    public static readonly HashSet<string> ReformatExtensions =
        new HashSet<string>()
        {
            ".nef", ".psd", ".jp2"
        };

    private BitmapSource DoTransformations(BitmapSource bitmapSource, Transformations transformations)
    {
        BitmapSource current = bitmapSource;

        foreach (KeyValuePair<Guid, string?> transformation in transformations._Transformations)
        {
            if (transformation.Key == Transformations.s_rotateTransform)
            {
                if (transformation.Value != null)
                {
                    Transform transform = new RotateTransform(int.Parse(transformation.Value));
                    current = new TransformedBitmap(current, transform);
                }
            }
            else if (transformation.Key == Transformations.s_mirrorTransform)
            {
                Transform transform = new ScaleTransform(-1.0, 1.0, 0.0, 0.0);
                current = new TransformedBitmap(current, transform);
            }
            else if (transformation.Key == Transformations.s_gammaTransform)
            {
                if (transformation.Value != null &&
                    double.TryParse(transformation.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double gammaValue))
                {
                    current = ApplyGamma(current, gammaValue);
                }
            }
        }

        return current;
    }

    private static BitmapSource ApplyGamma(BitmapSource bitmapSource, double gamma)
    {
        if (gamma <= 0.0 || double.IsNaN(gamma) || double.IsInfinity(gamma))
            return bitmapSource;

        BitmapSource source = bitmapSource;

        if (source.Format != PixelFormats.Bgra32)
        {
            source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0.0);
            source.Freeze();
        }

        int stride = source.PixelWidth * (source.Format.BitsPerPixel / 8);
        byte[] pixels = new byte[source.PixelHeight * stride];
        source.CopyPixels(pixels, stride, 0);

        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = GammaCorrectChannel(pixels[i], gamma);
            pixels[i + 1] = GammaCorrectChannel(pixels[i + 1], gamma);
            pixels[i + 2] = GammaCorrectChannel(pixels[i + 2], gamma);
        }

        WriteableBitmap corrected = new WriteableBitmap(source.PixelWidth, source.PixelHeight, source.DpiX, source.DpiY, PixelFormats.Bgra32, null);
        corrected.WritePixels(new Int32Rect(0, 0, corrected.PixelWidth, corrected.PixelHeight), pixels, stride, 0);
        corrected.Freeze();

        return corrected;
    }

    private static byte GammaCorrectChannel(byte channel, double gamma)
    {
        double normalized = channel / 255.0;
        double corrected = Math.Pow(normalized, 1.0 / gamma) * 255.0;

        return (byte)Math.Clamp((int)Math.Round(corrected), 0, 255);
    }


    private BitmapSource LoadBitmapFromPath(string path, Transformations transformations, int? scaleWidth)
    {
        bool ignoreColorProfile = false;

        while (true)
        {
            try
            {
                BitmapImage image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                if (scaleWidth != null)
                {
                    image.DecodePixelWidth = scaleWidth.Value;
                }

                if (ignoreColorProfile)
                {
                    image.CreateOptions |= BitmapCreateOptions.IgnoreColorProfile;
                }

                image.UriSource = new Uri(path);
                image.EndInit();
                image.Freeze();

                return DoTransformations(image, transformations);
            }
            catch (FileFormatException)
            {
                if (ignoreColorProfile)
                    throw;
                ignoreColorProfile = true;
            }
        }
    }

    private BitmapSource LoadThroughEmgu(string filename)
    {
        using Mat mat = Emgu.CV.CvInvoke.Imread(filename, ImreadModes.Unchanged);

        //      using Mat matOut = new Mat(512, 512, mat.Depth, mat.NumberOfChannels);
//

        return mat.ToBitmapSource();
//        Array ary = matOut.GetData(
//        CvInvoke.ResizeForFrame(mat, matOut, new System.Drawing.Size(512, 512));
//        mat.Save($"c:\\temp\\{baseName}-1.jpg");
//        string outFile = $"c:\\temp\\{baseName}-2.jpg";
//        matOut.Save(outFile);
//
//        img.Source = new BitmapImage(new Uri(outFile));
//        // PortableImage image = J2kImage.FromFile(filename);
//
//        //                BitmapSource bsrc = BitmapSource.Create(mat.Width, mat.Height, 300, 300, PixelFormats.Bgr24, ))
//        //                img.Source = new CachedBitmap()
    }

    public static BitmapSource CreatePlaceholderImage(string text, double size = 36.0)
    {
        DrawingVisual visual = new DrawingVisual();
        DrawingContext context = visual.RenderOpen();

        Point pt = new Point(10, 10);
        Brush brush = Brushes.Blue;
        DpiScale dpi = App.State.DpiScale;

        context.DrawRectangle(Brushes.White, null, new Rect(0, 0, 512, 512));
        context.DrawText(
            new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Calibri"),
                size,
                brush,
                dpi.PixelsPerDip),
            pt);

        context.Close();

        RenderTargetBitmap bitmap = new RenderTargetBitmap(512, 512, 300, 300, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        return bitmap;
    }

    private BitmapImage LoadBitmapThroughDecoder(string path, Transformations transformations)
    {
        bool ignoreColorProfile = false;
        string extension = Path.GetExtension(path.ToLowerInvariant());

        while (true)
        {
            try
            {
                BitmapSource source;

                try
                {
                    if (SkipExtensions.Contains(extension))
                    {
                        source = CreatePlaceholderImage($"{extension.ToUpperInvariant()} FILE");
                    }
                    else if (ComingSoonExtensions.Contains(extension))
                    {
                        source = CreatePlaceholderImage($"{extension.ToUpperInvariant()} FILE");
                    }
                    else
                    {
                        source = LoadBitmapFromPath(path, transformations, null);
                    }

                    // this will fail with some (all?) NEF files trying to copy the metadata, even if we specify to ignore the color
                    // profile. LoadBitmapFromPath seems to recover from this.

                    // its unclear if we lose anything by using LoadBitmapFromPath (which just loads creates the BitmapImage using
                    // the path. Some forum comments imply that you miss out on some codecs just going the BitmapImage route.

                    // if that turns out to be the case, then we can first try using BitmapDecoder, and if it fails we can
                    // fall back to BitmapImage, then call back on LoadThroughEmgu (which will be necessary for jp2 files, at the very
                    // least.

//                    BitmapCreateOptions options = ignoreColorProfile ? BitmapCreateOptions.IgnoreColorProfile : BitmapCreateOptions.None;
//                    BitmapDecoder decoder = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.Default);
//
//                    BitmapFrame frame = decoder.Frames[0];
//                    source = frame;
//
//                    if (source.Metadata != null)
//                    {
//                        ImageMetadata cloned = source.Metadata.Clone();
//                    }
                }
                catch
                {
                    // don't try to use emgu for NEF files -- it will just get the thumbnail. rethrow in this case
                    if (path.ToLowerInvariant().EndsWith(".nef"))
                        throw;
                    // we only use emgu for full fidelity conversions. if we didn't manage to get a
                    // format derivative to work with, then fail
                    source = LoadThroughEmgu(path);
                }

                JpegBitmapEncoder encoder = new();

                encoder.QualityLevel = 100;
                encoder.Frames.Add(BitmapFrame.Create(source));

                using MemoryStream memoryStream = new MemoryStream();
                encoder.Save(memoryStream);

                BitmapImage image = new();
                image.BeginInit();
//                if (scaleWidth != null)
//                {
//                    image.DecodePixelWidth = scaleWidth.Value;
//                }

                if (ignoreColorProfile)
                {
                    image.CreateOptions |= BitmapCreateOptions.IgnoreColorProfile;
                }

                image.StreamSource = new MemoryStream(memoryStream.ToArray());
                image.EndInit();

                return image;
            }
            catch (FileFormatException)
            {
                if (ignoreColorProfile)
                    throw;
                ignoreColorProfile = true;
            }
        }
    }

    /*----------------------------------------------------------------------------
        %%Function: ScaleBitmap
        %%Qualified: Thetacat.Model.ImageCaching.ImageCache.ScaleBitmap

        We assume all transformations have already been done on the source
        bitmap
    ----------------------------------------------------------------------------*/
    BitmapSource ScaleBitmap(BitmapSource fullImage, double scaleFactor)
    {
        TransformedBitmap transformed = new TransformedBitmap(fullImage, new ScaleTransform(scaleFactor, scaleFactor));
        return transformed;
    }

    private static Dictionary<string, int> s_formatPriorities =
        new()
        {
            { "image/png", 0 },
            { "image/bmp", 1 },
            { "image/gif", 5 },
            { "image/jpeg", 10 },
        };

    BitmapSource GetTransformedFullFidelityImage(string pathToRawImage, Guid mediaId, string md5, Transformations transformations)
    {
        BitmapSource? fullImage = null;
        MediaItem mediaItem = App.State.Catalog.GetMediaFromId(mediaId);
        string lowerPath = pathToRawImage.ToLowerInvariant();
        string extension = Path.GetExtension(lowerPath);

        // first get a readable source for this image
        if (ReformatExtensions.Contains(extension) || ComingSoonExtensions.Contains(extension) || SkipExtensions.Contains(extension))
        {
            BitmapSource? pendingBitmap;

            if (!App.State.Derivatives.TryGetFormatDerivative(
                    mediaId,
                    md5,
                    s_formatPriorities,
                    transformations,
                    out DerivativeItem? formatDerivative,
                    out pendingBitmap))
            {
                // check to see if we have a non-transformed version available
                if (App.State.Derivatives.TryGetFormatDerivative(
                        mediaId,
                        md5,
                        s_formatPriorities,
                        Transformations.Empty,
                        out formatDerivative,
                        out pendingBitmap))
                {
                    // ok, do the transformations and save them
                    if (pendingBitmap != null)
                        fullImage = DoTransformations(pendingBitmap, transformations);
                    else
                        fullImage = LoadBitmapFromPath(formatDerivative.Path.Local, transformations, null);
                }
                else
                {
                    // first get an untransformed full fidelity version
                    fullImage = LoadBitmapThroughDecoder(pathToRawImage, Transformations.Empty);

                    if (!transformations.IsEmpty)
                    {
                        // save the pre-transform derivative
                        fullImage.Freeze();
                        App.State.Derivatives.QueueSaveReformatImage(mediaItem, md5, Transformations.Empty, fullImage);

                        // and transform it
                        fullImage = DoTransformations(fullImage, transformations);
                    }
                }

                fullImage.Freeze();
                App.State.Derivatives.QueueSaveReformatImage(mediaItem, md5, transformations, fullImage);
            }
            else
            {
                if (pendingBitmap != null)
                    fullImage = DoTransformations(pendingBitmap, transformations);
                else
                    fullImage = LoadBitmapFromPath(formatDerivative.Path.Local, transformations, null);
            }
        }
        else
        {
            // we didn't have to reformat it, so the raw image is our source of full fidelity truth.
            fullImage = LoadBitmapFromPath(pathToRawImage, transformations, null);
        }

        return fullImage;
    }

    struct BitmapOrPath
    {
        public BitmapSource? bitmap;
        public Thetacat.Util.PathSegment? path;
    }

    /*----------------------------------------------------------------------------
        %%Function: GetBitmapSourceForMediaItemDerivative
        %%Qualified: Thetacat.Model.ImageCaching.ImageCache.GetBitmapSourceForMediaItemDerivative

        Get a BitmapSource for a media item. This will check to see if we have
        a derivative already, and if not, it will create one (and queue it
        for saving)
    ----------------------------------------------------------------------------*/
    BitmapOrPath GetBitmapSourceForMediaItemDerivative(
        MediaItem mediaItem, string pathToImageSource, int originalWidth, double aspectRatio, string md5,
        Derivatives.OnDerivativeWorkCompleteDelegate? onDerivativeWorkComplete, Transformations transformations)
    {
        BitmapOrPath result;

        result.path = null;
        result.bitmap = null;

        // get all the scale factors to generate. The [0] item is the requested scale factor for this cache type
        // and is what should be returned to the caller
        double[] scaleFactors = GetAllScaleFactorsForTarget(originalWidth, aspectRatio);
        int[] targetWidths = new int[scaleFactors.Length];
        bool scaling = false;

        if (Derivatives.CompareDoubles(scaleFactors[0], 1.0, 4) != 0)
        {
            scaling = true;
            for (int i = 0; i < scaleFactors.Length; i++)
                targetWidths[i] = (int)Math.Floor(originalWidth * scaleFactors[i]);
        }

        // if we have a resampled derivative matching transformations, use it
        // else if we have a fullImage, use it to scale to a resampled derivative (and queue it as a new derivative)
        // else if we have a pathToFullImage, use that as the source to resample (and queue it as a new derivative)
        // else use the original ImagePathToSourceas the source to resample (and queue it as a new derivative)

        // see if we can find a derivative matching our scale factor (this can fail if we are full fidelity and we don't
        // need to transcode)
        if (App.State.Derivatives.TryGetResampledDerivative(
                mediaItem.ID,
                md5,
                scaleFactors[0],
                transformations,
                out DerivativeItem? derivative,
                out BitmapSource? pendingBitmap,
                0.02))
        {
            if (pendingBitmap != null)
            {
                // we haven't saved this yet, so use this bitmap
                result.bitmap = pendingBitmap;
            }
            else
            {
                // perfect match. use it. don't do any transformations because we matched a transformed derivative
                if (m_favorDerivativePathOverImageCache)
                    result.path = derivative.Path;
                else
                    result.bitmap = LoadBitmapFromPath(derivative.Path.Local, Transformations.Empty, m_target == Target.FullFidelity ? null : targetWidths[0]);
            }
        }
        else
        {
            // we didn't find a match for what we want exactly. get a full fidelity image with the correct transformation
            // (this might get transcoded). (this will save any interim transform steps as derivative items)
            BitmapSource? fullImage = GetTransformedFullFidelityImage(pathToImageSource, mediaItem.ID, md5, transformations);

            // and now scale it to the size we want, if necessary
            if (scaling)
            {
                // opportunistically generate other scale factors we care about since we already have the full
                // fidelity derivative
                // skip the [0] since that's what we will generate and return later
                for (int i = 1; i < scaleFactors.Length; i++)
                {
                    if (App.State.Derivatives.TryGetResampledDerivative(
                            mediaItem.ID,
                            md5,
                            scaleFactors[i],
                            transformations,
                            out DerivativeItem? _,
                            out BitmapSource? _,
                            0.02))
                    {
                        // we already have a derivative for this scale factor...
                        continue;
                    }

                    BitmapSource other = ScaleBitmap(fullImage, scaleFactors[i]);
                    other.Freeze();
                    // there's nobody to inform about this derivative work complete since nobody explicitly asked for it...
                    App.State.Derivatives.QueueSaveResampledImage(mediaItem, md5, transformations, other, scaleFactors[i], null /*onDerivativeWorkComplete*/);
                }

                result.bitmap = ScaleBitmap(fullImage, scaleFactors[0]);
                result.bitmap.Freeze();
                App.State.Derivatives.QueueSaveResampledImage(mediaItem, md5, transformations, result.bitmap, scaleFactors[0], onDerivativeWorkComplete);
            }
            else
            {
                result.bitmap = fullImage;
            }
        }

        return result;
    }

    /*----------------------------------------------------------------------------
        %%Function: DoImageLoaderWork
        %%Qualified: Thetacat.Model.MediaExplorerCollection.DoImageLoaderWork

        This processes the image on the background thread according to the cache
        type and media properties.

        Derivative types:
        This will take care of getting a getting a derivative type if necessary
        (because we need to reformat it)

        Resample:
        Resample the image to a lower resolution if we aren't a full fidelity
        cache.

        Derivative transforms:
        This will also apply transormations and cache the derivative

        MEMORY WARNING: When we don't have a derivative, we will scale/transform
        the image. Transformations are created on-demand from the original (full
        fidelity) source. THis means that the scaled version we are showing is
        actually the FULL IMAGE but scaled. This means we spend all the memory
        for this. When we reload, we will grab the derivative which is only the
        bytes we need.

        To get around this, we could opportunistically reload the derivative
        cache to actually load the lower fidelity image thus freeing resources.

        this would require knowing when the derivative is written to disk and then
        we could free and reload. or just live with the awful memory consumption
        until you close and reopen the app...
    ----------------------------------------------------------------------------*/
    void DoImageLoaderWork(IEnumerable<ImageLoaderWork> workItems, Consumer<ImageLoaderWork>.ShouldAbortDelegate shouldAbort)
    {
        foreach (ImageLoaderWork item in workItems)
        {
            if (shouldAbort())
                return;

            if (item.PathToImage == null)
            {
                App.LogForApp(EventType.Warning, $"skipping null path");
                continue;
            }

            MediaItem mediaItem = App.State.Catalog.GetMediaFromId(item.MediaKey);
            Transformations transformations = item.Transformations;

            try
            {
                BitmapOrPath bitmapOrPath = GetBitmapSourceForMediaItemDerivative(
                    mediaItem,
                    item.PathToImage,
                    item.OriginalWidth!.Value,
                    item.AspectRatio,
                    item.MD5,
                    item.OnDerivativeWorkComplete,
                    transformations);

                if (bitmapOrPath.bitmap != null)
                {
                    int pixelsCached = bitmapOrPath.bitmap.PixelHeight * bitmapOrPath.bitmap.PixelWidth * 4;

                    Interlocked.Add(ref m_cacheSize, pixelsCached);
                    Interlocked.Add(ref m_numImages, 1);
                }

                InternalSetBitmapForItem(item.MediaKey, bitmapOrPath);
            }
            catch (Exception e)
            {
                App.LogForApp(EventType.Critical, $"can't load image: {item.PathToImage}: {e}");
                BitmapSource error = CreatePlaceholderImage($"cache failed");
                InternalSetBitmapForItem(item.MediaKey, new BitmapOrPath { bitmap = error });
            }
        }
    }

    private void InternalSetBitmapForItem(Guid mediaId, BitmapOrPath bitmapOrPath)
    {
        BitmapSource? targetBitmap = bitmapOrPath.bitmap;

        if (Items.TryGetValue(mediaId, out ImageCacheItem? cacheItem))
        {
            if (targetBitmap != null && !targetBitmap.IsFrozen)
                targetBitmap.Freeze();

            bool fNeedTrigger =
                !(cacheItem.Image == null && targetBitmap == null && cacheItem.DerivativePath == null && bitmapOrPath.path == null);

            cacheItem.Image = targetBitmap;
            cacheItem.DerivativePath = bitmapOrPath.path;

            if (fNeedTrigger)
                TriggerImageCacheUpdatedEvent(cacheItem.MediaId);

            cacheItem.IsLoadQueued = false; // we're done
        }
    }

    private long m_cacheSize = 0;
    private long m_numImages = 0;

    public long CacheSize => m_cacheSize;
    public long NumImages => m_numImages;

#endregion
}
