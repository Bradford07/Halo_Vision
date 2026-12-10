// Author: Cal Peters
// Finds and activates the HoloLens 2 colored camera using window API dependencies

using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using System.Threading;
using System.Runtime.Serialization;

// Enable live camera APIs
// Anything inside #if ENABLE_WIND_SUPPORT will not run outside the headset as it requires Microsoft's UWP 
#if ENABLE_WINMD_SUPPORT
using Microsoft.MixedReality.OpenXR;
using UnityEngine.XR;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Devices.Core;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Perception.Spatial;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.MediaProperties;
#endif

public class SensorCapture : MonoBehaviour
{
    public RawImage cameraPreview;
    public TextMeshProUGUI cameraStatus;

    // Limit status updates to once per second
    private float nextStatusUpdateTime = 0f;
    private string statusMessage = "Camera Status: Waiting...";
    private RenderTexture frameTexture;
    public Texture LatestFrame => frameTexture;

    // Start Capture Controls
    [SerializeField]
    private bool captureOnStart = true;
    [SerializeField]
    private bool useWebcamInEditor = false;

    private volatile bool captureRequested = false;
    public bool IsCaptureRequested => captureRequested;

    public int FrameVersion { get; private set; }
    private FrameGeometry frameGeometry;

    public bool TryGetFrameGeometry(out FrameGeometry geometry)
    {
        geometry = frameGeometry;
        return captureRequested && geometry.IsValid;
    }

    // A snapshot of the pose and calibrated pixel rays for one uploaded frame.
    public readonly struct FrameGeometry
    {
        internal const int RayColumns = 33;
        internal const int RayRows = 19;

        private readonly Vector2[] rays;
        private readonly int width;
        private readonly int height;
        public int FrameVersion { get; }
        public Matrix4x4 CameraToWorld { get; }
        internal bool IsValid => rays != null;

        internal FrameGeometry(int frameVersion, Matrix4x4 cameraToWorld, Vector2[] rays, int width, int height)
        {
            FrameVersion = frameVersion;
            CameraToWorld = cameraToWorld;
            this.rays = rays;
            this.width = width;
            this.height = height;
        }

        // UVs use the uploaded texture's bottom-left origin. Interpolate the
        // calibration samples so this lookup stays independent of WinRT.
        public Ray GetWorldRay(Vector2 uv)
        {
            // Normalized texture coordinates address pixel centers at (n + 0.5) / size.
            float x = Mathf.Clamp01((uv.x * width - 0.5f) / (width - 1)) * (RayColumns - 1);
            float y = Mathf.Clamp01((uv.y * height - 0.5f) / (height - 1)) * (RayRows - 1);
            int col = Mathf.Min((int)x, RayColumns - 2);
            int row = Mathf.Min((int)y, RayRows - 2);
            int lower = row * RayColumns + col;
            int upper = lower + RayColumns;
            Vector2 bottom = Vector2.Lerp(rays[lower], rays[lower + 1], x - col);
            Vector2 top = Vector2.Lerp(rays[upper], rays[upper + 1], x - col);
            Vector2 point = Vector2.Lerp(bottom, top, y - row);

            Vector3 origin = CameraToWorld.MultiplyPoint3x4(Vector3.zero);
            Vector3 direction = CameraToWorld.MultiplyVector(new Vector3(point.x, point.y, 1f));
            return new Ray(origin, direction);
        }
    }

    #if ENABLE_WINMD_SUPPORT
        // HoloLens camera capture components
        private MediaCapture mediaCapture;
        private MediaFrameReader frameReader;
        private MediaFrameSource cameraSource;

        private bool isInitializing = false;
        private bool isShuttingDown = false;

        private bool readerRunning = false;
        private bool readerBusy = false;

        private int frameCount = 0;
        private int nullFrameCount = 0;
        private int bitmapCount = 0;

        // Camera initialization and cleanup can occur on different threads
        // Protects shared camera state from concurrent changes
        private readonly object cameraLock = new object();

        // Latest frame bytes written by the camera thread and read by Update()
        private readonly object frameLock = new object();
        private byte[] frameBuffer;
        private int frameWidth;
        private int frameHeight;
        private bool hasNewFrame = false;
        private SpatialCoordinateSystem frameCoordinates;
        private CameraIntrinsics frameIntrinsics;
        private Texture2D uploadTexture;

        private readonly List<XRInputSubsystem> inputSubsystems = new List<XRInputSubsystem>();
        private XRInputSubsystem inputSubsystem;
        private SpatialCoordinateSystem sceneCoordinates;
        private CameraIntrinsics cachedIntrinsics;
        private Vector2[] cachedRays;
    #else
        private WebCamTexture webcam;
    #endif

    void Awake()
    {
        captureRequested = captureOnStart;
    }

    // Start is called before the first frame update
    void Start()
    {
        if(cameraPreview != null)
        {
            cameraPreview.color = Color.white;
        }
        
        #if ENABLE_WINMD_SUPPORT
            InitializeCamera();
        #else
            if(useWebcamInEditor)
            {
                webcam = new WebCamTexture();
                if(captureRequested) webcam.Play();
                statusMessage = "Camera Status: Editor webcam";
            }
            else
            {
                statusMessage = "Camera Status: UWP required";
            }
        #endif

    }

    // Update is called once per frame
    // UI updates here so it stays on main thread
    void Update()
    {
        UploadLatestFrame();

        // Refresh diagnostic text once per second instead of every frame.
        if(Time.unscaledTime < nextStatusUpdateTime)
            return;

        nextStatusUpdateTime = Time.unscaledTime + 1f;

        if(cameraStatus == null) return;

        // Volatile.Read allows reading values from other threads safely
        #if ENABLE_WINMD_SUPPORT
            cameraStatus.text =
                Volatile.Read(ref statusMessage) +
                "\nValid Frames: " + Volatile.Read(ref frameCount) +
                "\nNull Frames: " + Volatile.Read(ref nullFrameCount) +
                "\nSoftwareBitmaps: " + Volatile.Read(ref bitmapCount) +
                "\nSpatial pose: " + (frameGeometry.IsValid ? "Available" : "Unavailable");
        #else
            cameraStatus.text = Volatile.Read(ref statusMessage);
        #endif

    }

    private void UploadLatestFrame()
    {
        #if ENABLE_WINMD_SUPPORT
            SpatialCoordinateSystem coordinates;
            CameraIntrinsics intrinsics;
            lock(frameLock)
            {
                if(!captureRequested || !hasNewFrame)
                    return;

                EnsureFrameTexture(frameWidth, frameHeight);

                if(uploadTexture == null || uploadTexture.width != frameWidth || uploadTexture.height != frameHeight)
                {
                    SafeDestroy(uploadTexture);
                    uploadTexture = new Texture2D(frameWidth, frameHeight, TextureFormat.BGRA32, false);
                }

                uploadTexture.LoadRawTextureData(frameBuffer);
                coordinates = frameCoordinates;
                intrinsics = frameIntrinsics;
                hasNewFrame = false;
            }

            // Send the pixels to the GPU (false does not build mipmaps)
            uploadTexture.Apply(false);

            Graphics.Blit(uploadTexture, frameTexture, new Vector2(1f, -1f), new Vector2(0f,1f));
            FrameVersion++;
            frameGeometry = LocateFrame(coordinates, intrinsics, uploadTexture.width, uploadTexture.height);
        #else
            if(webcam == null || !webcam.isPlaying || !webcam.didUpdateThisFrame)
                return;

            EnsureFrameTexture(webcam.width, webcam.height);
            Graphics.Blit(webcam, frameTexture);
            FrameVersion++;
        #endif
    }

    private void EnsureFrameTexture(int width, int height)
    {
        if(frameTexture != null && frameTexture.width == width && frameTexture.height == height)
            return;

        if(frameTexture != null)
        {
            frameTexture.Release();
            SafeDestroy(frameTexture);
        }

        frameTexture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32);
        frameTexture.Create();

        if(cameraPreview != null)
        {
            cameraPreview.texture = frameTexture;
        }
    }

    private static void SafeDestroy(UnityEngine.Object obj)
    {
        if (obj == null) return;
        if (Application.isPlaying) Destroy(obj);
        else DestroyImmediate(obj);
    }

    // Begin streaming capture frames
    public void StartCapture()
    {
        SetCaptureRequested(true);
    }

    // Stop streaming camera frames (turns off the camera)
    public void StopCapture()
    {
        SetCaptureRequested(false);
    }

    private void SetCaptureRequested(bool requested)
    {
        #if ENABLE_WINMD_SUPPORT
            lock(cameraLock)
            {
                captureRequested = requested;
            }

            if(!requested)
            {
                lock(frameLock)
                {
                    hasNewFrame = false;
                    frameCoordinates = null;
                    frameIntrinsics = null;
                }
                frameGeometry = default;
            }

            ApplyCaptureState();
        #else
            captureRequested = requested;
            if(webcam != null)
            {
                if(requested && !webcam.isPlaying) webcam.Play();
                else if(!requested && webcam.isPlaying) webcam.Stop();
            }
        #endif
    }

    // Initialize the live camera and display its status
#if ENABLE_WINMD_SUPPORT
    private FrameGeometry LocateFrame(SpatialCoordinateSystem coordinates, CameraIntrinsics intrinsics, int width, int height)
    {
        if(coordinates == null || intrinsics == null)
            return default;

        try
        {
            if(width < 2 || height < 2 || intrinsics.ImageWidth != (uint)width || intrinsics.ImageHeight != (uint)height)
                return default;

            SpatialCoordinateSystem scene = GetSceneCoordinates();
            if(scene == null)
                return default;

            var transform = coordinates.TryGetTransformTo(scene);
            if(!transform.HasValue)
                return default;

            // Transpose WinRT's row-vector matrix for Unity. Flip Z in both
            // spaces to convert from right-handed camera and scene axes.
            var m = transform.Value;
            var cameraToWorld = new Matrix4x4(
                new Vector4(m.M11, m.M12, -m.M13, m.M14),
                new Vector4(m.M21, m.M22, -m.M23, m.M24),
                new Vector4(-m.M31, -m.M32, m.M33, -m.M34),
                new Vector4(m.M41, m.M42, -m.M43, m.M44));

            return new FrameGeometry(FrameVersion, cameraToWorld, GetCalibratedRays(intrinsics, width, height), width, height);
        }
        catch(System.Runtime.InteropServices.COMException)
        {
            // Tracking can disappear temporarily. The 2D camera still works.
            sceneCoordinates = null;
            return default;
        }
    }

    private SpatialCoordinateSystem GetSceneCoordinates()
    {
        if(inputSubsystem != null && inputSubsystem.running && sceneCoordinates != null)
            return sceneCoordinates;

        if(inputSubsystem == null || !inputSubsystem.running)
        {
            if(inputSubsystem != null)
                inputSubsystem.trackingOriginUpdated -= OnTrackingOriginUpdated;

            inputSubsystem = null;
            sceneCoordinates = null;
            SubsystemManager.GetInstances(inputSubsystems);
            foreach(var subsystem in inputSubsystems)
            {
                if(!subsystem.running)
                    continue;

                inputSubsystem = subsystem;
                inputSubsystem.trackingOriginUpdated += OnTrackingOriginUpdated;
                break;
            }
        }

        sceneCoordinates = PerceptionInterop.GetSceneCoordinateSystem(Pose.identity) as SpatialCoordinateSystem;
        return sceneCoordinates;
    }

    private void OnTrackingOriginUpdated(XRInputSubsystem subsystem)
    {
        sceneCoordinates = null;
        frameGeometry = default;
    }

    private Vector2[] GetCalibratedRays(CameraIntrinsics intrinsics, int width, int height)
    {
        if(cachedIntrinsics != null &&
            cachedIntrinsics.ImageWidth == (uint)width &&
            cachedIntrinsics.ImageHeight == (uint)height &&
            cachedIntrinsics.FocalLength == intrinsics.FocalLength &&
            cachedIntrinsics.PrincipalPoint == intrinsics.PrincipalPoint &&
            cachedIntrinsics.RadialDistortion == intrinsics.RadialDistortion &&
            cachedIntrinsics.TangentialDistortion == intrinsics.TangentialDistortion)
            return cachedRays;

        int count = FrameGeometry.RayColumns * FrameGeometry.RayRows;
        var pixels = new Windows.Foundation.Point[count];
        var unprojected = new System.Numerics.Vector2[count];
        for(int row = 0; row < FrameGeometry.RayRows; row++)
        {
            double v = row / (double)(FrameGeometry.RayRows - 1);
            for(int col = 0; col < FrameGeometry.RayColumns; col++)
            {
                double u = col / (double)(FrameGeometry.RayColumns - 1);
                // The texture uses a bottom-left origin after the upload flip;
                // the native camera calibration uses a top-left origin.
                pixels[row * FrameGeometry.RayColumns + col] = new Windows.Foundation.Point(
                    u * (width - 1),
                    (1.0 - v) * (height - 1));
            }
        }

        intrinsics.UnprojectPixelsAtUnitDepth(pixels, unprojected);
        var rays = new Vector2[count];
        for(int i = 0; i < count; i++)
        {
            var ray = unprojected[i];
            if(float.IsNaN(ray.X) || float.IsInfinity(ray.X) || float.IsNaN(ray.Y) || float.IsInfinity(ray.Y))
                return null;

            rays[i] = new Vector2(ray.X, ray.Y);
        }

        cachedIntrinsics = intrinsics;
        cachedRays = rays;
        return rays;
    }

    private void InitializeCamera()
    {

        // Prevent duplicate initialization or startup druing shutdown
        lock(cameraLock)
        {
            if(isInitializing || isShuttingDown || mediaCapture != null)
            {
                return;
            }

            isInitializing = true;
        }
        Volatile.Write(ref statusMessage, "Camera Status: Initializing...");

        MediaCapture capture = null;

        try
        {
            capture = new MediaCapture();

            var settings = new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                // CPU memory allows inspection of SoftwareBitmap frames
                MemoryPreference = MediaCaptureMemoryPreference.Cpu
            };

            lock(cameraLock)
            {
                mediaCapture = capture;
            }

            // Camera initialization is asynchronous and must finish before searching for camera sources
            var initialization = mediaCapture.InitializeAsync(settings);


            initialization.Completed = (operation, status) =>
            {
          
                bool shouldDispose;

                lock(cameraLock)
                {
                    isInitializing = false;

                    // Check if camera was shut down while initializing
                    shouldDispose = isShuttingDown || status != AsyncStatus.Completed;

                    if(shouldDispose)
                    {
                        mediaCapture = null;
                    }
                }

                if(shouldDispose)
                {
                    capture.Dispose();
                    if(status != AsyncStatus.Completed)
                    {
                        Volatile.Write(ref statusMessage, "Camera Error: Initialization failed");
                    }
                }
                else
                {
                    // Initialization succeeded now locate a compatible color camera
                    FindCameraSource();
                }
            };

        }
        catch(System.Exception ex)
        {
            lock(cameraLock)
            {
                isInitializing = false;
                mediaCapture = null;
            }

            if(capture != null)
                capture.Dispose();

            Volatile.Write(ref statusMessage, "Camera Error: " + ex.Message);
        }
    }

    private void FindCameraSource()
    {
        // Find a 896x504 NV12 color format, preferring the highest frame rate (several share this resolution)
        MediaFrameSource bestSource = null;
        MediaFrameFormat bestFormat = null;
        double bestFps = 0;

        foreach(var source in mediaCapture.FrameSources.Values)
        {
            if(source.Info.SourceKind != MediaFrameSourceKind.Color)
                continue;

            foreach(var format in source.SupportedFormats)
            {
                if(format.VideoFormat == null)
                    continue;

                if(!string.Equals(format.Subtype, MediaEncodingSubtypes.Nv12, System.StringComparison.OrdinalIgnoreCase))
                    continue;

                //Use smaller camera format to lessen memory size from higher resolutions
                if(format.VideoFormat.Width != 896 || format.VideoFormat.Height != 504)
                    continue;

                // Frame rate is stored as a fraction (e.g. 30/1); guard against a zero denominator
                double fps = format.FrameRate.Denominator == 0 ? 0 :
                    (double)format.FrameRate.Numerator / format.FrameRate.Denominator;

                if(bestFormat == null || fps > bestFps)
                {
                    bestSource = source;
                    bestFormat = format;
                    bestFps = fps;
                }
            }
        }

        if(bestFormat == null)
        {
            Volatile.Write(ref statusMessage, "Camera Error: 896x504 NV12 not found");
            return;
        }

        cameraSource = bestSource;
        Volatile.Write(ref statusMessage, "Camera Status: Selecting 896x504 @ " + bestFps.ToString("0") + " fps...");

        try
        {
            // Configure the selected camera format asynchronously
            var operation = bestSource.SetFormatAsync(bestFormat);

            operation.Completed = (asyncOperation, status) =>
            {
                if(status == AsyncStatus.Completed)
                {
                    // Shutdown may have occured during formatting
                    lock(cameraLock)
                    {
                        if(isShuttingDown)
                            return;
                    }

                    CreateFrameReader();
                }
                else
                {
                    Volatile.Write(ref statusMessage, "Camera Error: Format selection failed");
                }
            };
        }
        catch (System.Exception ex)
        {
            Volatile.Write(ref statusMessage, "Format Error: " + ex.Message);
        }
    }

    private void CreateFrameReader()
    {
        Volatile.Write(ref statusMessage, "Camera Status: Creating frame reader...");

        try
        {
            // Create a reader for the selected camera source
            // Convert the NV12 format to BGRA8 (4 bytes per pixel)
            var operation = mediaCapture.CreateFrameReaderAsync(cameraSource, MediaEncodingSubtypes.Bgra8);

            operation.Completed = (asyncOperation, status) =>
            {
                if(status != AsyncStatus.Completed)
                {
                    Volatile.Write(ref statusMessage, "Camera Error: Failed to create frame reader");
                    return;
                }

                MediaFrameReader reader = null;

                try
                {
                    reader = asyncOperation.GetResults();

                    lock(cameraLock)
                    {
                        // Check if shutdown was initiated drung frame reader creation
                        if(isShuttingDown)
                        {
                            reader.Dispose();
                            return;
                        }

                        frameReader = reader;
                    }

                    // Register the callback that receives incoming camera frames
                    reader.FrameArrived += OnFrameArrived;

                    Volatile.Write(ref statusMessage, "Camera Status: Ready");

                    // Start the reader only if capture is currently wanted
                    ApplyCaptureState();

                }
                catch(System.Exception ex)
                {
                    Volatile.Write(ref statusMessage, "Reader Error: " + ex.Message);
                }
            };
        }
        catch(System.Exception ex)
        {
            Volatile.Write(ref statusMessage, "Reader Error: " + ex.Message);
        }
    }

    // Start or stop the reader so it matches captureRequested.
    private void ApplyCaptureState()
    {
        MediaFrameReader reader;

        lock(cameraLock)
        {
            if(isShuttingDown || frameReader == null || readerBusy)
                return;

            if(captureRequested == readerRunning)
                return;

            reader = frameReader;
            readerBusy = true;
        }

        if(captureRequested)
            StartFrameReader(reader);
        else
            StopFrameReader(reader);
    }

    private void StartFrameReader(MediaFrameReader reader)
    {
        Volatile.Write(ref statusMessage, "Camera Status: Starting frame reader...");

        try
        {
            // Start receiving camera frames asynchronously
            var operation = reader.StartAsync();

            operation.Completed = (asyncOperation, status) =>
            {
                bool started = false;

                try
                {
                    // Operation succesful at API level
                    if(status != AsyncStatus.Completed)
                    {
                        Volatile.Write(ref statusMessage, "Camera Error: Failed to start reader");
                    }
                    else
                    {
                        var result = asyncOperation.GetResults();

                        // Frame reader started successfully
                        if(result == MediaFrameReaderStartStatus.Success)
                        {
                            started = true;
                            Volatile.Write(ref statusMessage,"Camera Status: Reader started!");
                        }
                        else
                        {
                            Volatile.Write(ref statusMessage,"Camera Error: Reader start status " + result);
                        }
                    }
                }
                catch(System.Exception ex)
                {
                    Volatile.Write(ref statusMessage, "Reader Error: " + ex.Message);
                }

                FinishReaderOperation(started);
            };
        }
        catch(System.Exception ex)
        {
            Volatile.Write(ref statusMessage,"Reader Error: " + ex.Message);
            FinishReaderOperation(false);
        }
    }

    // Stop collecting frames from the camera
    private void StopFrameReader(MediaFrameReader reader)
    {
        Volatile.Write(ref statusMessage, "Camera Status: Stopping frame reader...");

        try
        {
            var operation = reader.StopAsync();

            operation.Completed = (asyncAction, status) =>
            {
                if(status == AsyncStatus.Completed)
                    Volatile.Write(ref statusMessage, "Camera Status: Stopped");
                else
                    Volatile.Write(ref statusMessage, "Camera Error: Failed to stop reader");
                
                FinishReaderOperation(false);
            };
        }
        catch(System.Exception ex)
        {
            Volatile.Write(ref statusMessage, "Reader Error: " + ex.Message);
            FinishReaderOperation(false);
        }
    }

    // Record the reader's new state and apply any change that occured during operation
    private void FinishReaderOperation(bool running)
    {
        lock(cameraLock)
        {
            readerBusy = false;
            readerRunning = running;

            // Do not retry if failed, wait for next capture request update
            if(captureRequested && !running)
                captureRequested = false;
        }
        
        ApplyCaptureState();
    }

    // Currently verifying successful receiving of camera data
    // Swap to displaying frames later
    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        // Get the newest available frame from the camera
        using (var frame = sender.TryAcquireLatestFrame())
        {
            if(frame == null)
            {
                // Safely increment frame counts
                Interlocked.Increment(ref nullFrameCount);
                return;
            }

            Interlocked.Increment(ref frameCount);

            var videoFrame = frame.VideoMediaFrame;

            if(videoFrame == null)
                return;

            SoftwareBitmap bitmap = videoFrame.SoftwareBitmap;

            if(bitmap == null)
                return;

            // Check bitmap and release it after
            // Bitmaps will be used for image rendering later
            // Use "using" to ensure Dispose() is called after block finishes
            using (bitmap)
            {
                if(bitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
                {
                    Volatile.Write(ref statusMessage, "Camera Error: Unexpected format " + bitmap.BitmapPixelFormat);
                    return;
                }

               
                int count = Interlocked.Increment(ref bitmapCount);

                // Record the camera format after receiving 30 valid bitmaps
                // Used to make sure bitmaps were being received
                if(count == 30)
                {

                    Volatile.Write(ref statusMessage,
                        "Camera Format: " + bitmap.BitmapPixelFormat +
                        "\nResolution: " + bitmap.PixelWidth + " x " + bitmap.PixelHeight
                    );
                }

                SpatialCoordinateSystem coordinates = null;
                CameraIntrinsics intrinsics = null;
                try
                {
                    coordinates = frame.CoordinateSystem;
                    intrinsics = videoFrame.CameraIntrinsics;
                }
                catch(System.Runtime.InteropServices.COMException)
                {
                    // A frame without tracking metadata is still usable for preview.
                }

                // The pixels and their tracking metadata must be replaced together.
                lock(frameLock)
                {
                    if(!captureRequested)
                        return;

                    int size = bitmap.PixelWidth * bitmap.PixelHeight * 4;

                    if(frameBuffer == null || frameBuffer.Length != size)
                        frameBuffer = new byte[size];

                    bitmap.CopyToBuffer(frameBuffer.AsBuffer());
                    frameWidth = bitmap.PixelWidth;
                    frameHeight = bitmap.PixelHeight;
                    frameCoordinates = coordinates;
                    frameIntrinsics = intrinsics;
                    hasNewFrame = true;
                }
            }
        }
    }


#endif

    // When the GameObject is destroyed, release the headset camera
    void OnDestroy()
    {
        #if ENABLE_WINMD_SUPPORT
            if(inputSubsystem != null)
                inputSubsystem.trackingOriginUpdated -= OnTrackingOriginUpdated;

            MediaCapture captureToDispose = null;
            MediaFrameReader readerToDispose = null;

            lock(cameraLock)
            {
                // Prevent async camera operations from continuing during shutdown
                isShuttingDown = true;

                readerToDispose = frameReader;
                frameReader = null;

                if(!isInitializing)
                {
                    captureToDispose = mediaCapture;
                    mediaCapture = null;
                }
            }

            if(readerToDispose != null)
            {
                // Stop getting frame events before releasing reader
                readerToDispose.FrameArrived -= OnFrameArrived;
                readerToDispose.Dispose();
            }

            if(captureToDispose != null)
            {
                captureToDispose.Dispose();
                SafeDestroy(uploadTexture);
            }
        #else
            if(webcam != null)
            {
                webcam.Stop();
                SafeDestroy(webcam);
            }
        #endif
        if(frameTexture != null)
        {
            frameTexture.Release();
        }
        SafeDestroy(frameTexture);
        
    }
}
