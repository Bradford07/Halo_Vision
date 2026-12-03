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
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Foundation;
using Windows.Graphics.Imaging;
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

    private bool captureRequested = false;

    public int FrameVersion { get; private set; }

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
        private Texture2D uploadTexture;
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
                "\nSoftwareBitmaps: " + Volatile.Read(ref bitmapCount);
        #else
            cameraStatus.text = Volatile.Read(ref statusMessage);
        #endif

    }

    private void UploadLatestFrame()
    {
        #if ENABLE_WINMD_SUPPORT
            lock(frameLock)
            {
                if(!hasNewFrame)
                    return;

                EnsureFrameTexture(frameWidth, frameHeight);

                if(uploadTexture == null || uploadTexture.width != frameWidth || uploadTexture.height != frameHeight)
                {
                    SafeDestroy(uploadTexture);
                    uploadTexture = new Texture2D(frameWidth, frameHeight, TextureFormat.BGRA32, false);
                }

                uploadTexture.LoadRawTextureData(frameBuffer);
                hasNewFrame = false;
            }

            // Send the pixels to the GPU (false does not build mipmaps)
            uploadTexture.Apply(false);

            Graphics.Blit(uploadTexture, frameTexture, new Vector2(1f, -1f), new Vector2(0f,1f));
            FrameVersion++;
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

                // Copy the pixels for Update() to upload to the GPU
                lock(frameLock)
                {
                    int size = bitmap.PixelWidth * bitmap.PixelHeight * 4;

                    if(frameBuffer == null || frameBuffer.Length != size)
                        frameBuffer = new byte[size];

                    bitmap.CopyToBuffer(frameBuffer.AsBuffer());
                    frameWidth = bitmap.PixelWidth;
                    frameHeight = bitmap.PixelHeight;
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
