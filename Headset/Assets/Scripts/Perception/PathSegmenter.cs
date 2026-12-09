//Author: Cal Peters
//Runs a segmentation model on camera frames from SensorCapture and produces a mask texture

using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Unity.Barracuda;
using UnityEngine.UI;

public class PathSegmenter : MonoBehaviour
{
    [SerializeField]
    private SensorCapture sensorCapture;

    [SerializeField]
    private NNModel modelAsset;

    [SerializeField]
    private Shader inputShader;

    [SerializeField]
    private WorkerFactory.Type backend = WorkerFactory.Type.ComputePrecompiled;

    [SerializeField]
    private int runEveryNFrames = 1;

    [SerializeField]
    private RawImage maskDisplay;
    private Model runtimeModel;
    private IWorker worker;

    // Resized camera frame copy filled by input shader
    private RenderTexture inputTexture;
    private Material inputMaterial;

    // Tracks already processed camera frames
    private int lastFrameVersion = -1;
    private int newFrameCount = 0;

    // Model output on the GPU: red channel = probability of the target class
    private RenderTexture maskTexture;

    // For other scripts (e.g. the future ground outline) to read the latest mask
    public Texture MaskTexture => maskTexture;
    public int MaskVersion { get; private set; }

    //Read from model file so different models dont require code changes
    private int inputWidth;
    private int inputHeight;

    // Start is called before the first frame update
    void Start()
    {
        if(modelAsset == null || sensorCapture == null || inputShader == null)
        {
            Debug.LogError("PathSegmenter: assign model, sensorCapture, and Shader");
            enabled = false;
            return;
        }

        // Convert imported assest into model Barracuda can run
        runtimeModel = ModelLoader.Load(modelAsset);

        TensorShape inputShape = new TensorShape(runtimeModel.inputs[0].shape);
        inputWidth = inputShape.width;
        inputHeight = inputShape.height;

        // Worker runs the model on backend
        worker = WorkerFactory.CreateWorker(backend, runtimeModel);

        inputTexture = new RenderTexture(inputWidth, inputHeight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);

        inputTexture.Create();

        inputMaterial = new Material(inputShader);

        // The wrapper's output is the same size as its input.
        // Linear, so values written by Barracuda aren't converted when read.
        maskTexture = new RenderTexture(inputWidth, inputHeight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        maskTexture.enableRandomWrite = true;
        maskTexture.Create();

        if(maskDisplay != null)
            maskDisplay.texture = maskTexture;

        Debug.Log("PathSegmenter: model loaded, input " + inputWidth + "x" + inputHeight + ", backend " + backend);
    }

    // Update is called once per frame
    void Update()
    {
        // On the next guidance session, wait for a new mask before showing it.
        if(maskDisplay != null && !maskDisplay.gameObject.activeInHierarchy)
            maskDisplay.enabled = false;

        Texture frame = sensorCapture.LatestFrame;
        int version = sensorCapture.FrameVersion;

        // Check for new frame from camera
        if(frame == null || version == lastFrameVersion)
            return;

        lastFrameVersion = version;
        newFrameCount++;

        // Limit computation if headset cant keep up
        if(newFrameCount % Mathf.Max(1, runEveryNFrames) != 0)
            return;

        RunModel(frame);
    }

    private void RunModel(Texture frame)
    {
        // Resize the frame for model input size
        Graphics.Blit(frame, inputTexture, inputMaterial);

        // Wrap texture as a tensor
        using(Tensor input = new Tensor(inputTexture, 3))
        {
            worker.Execute(input);
        }

        // Copy the output into the mask texture, staying on the GPU (no waiting)
        Tensor output = worker.PeekOutput();
        output.ToRenderTexture(maskTexture);
        MaskVersion++;
        if(maskDisplay != null)
            maskDisplay.enabled = maskDisplay.gameObject.activeInHierarchy;
    }


    void OnDestroy()
    {
        worker?.Dispose();

        if(inputTexture != null)
        {
            inputTexture.Release();
            Destroy(inputTexture);
        }

        if(inputMaterial != null)
            Destroy(inputMaterial);

        if(maskTexture != null)
        {
            maskTexture.Release();
            Destroy(maskTexture);
        }
    }
}
