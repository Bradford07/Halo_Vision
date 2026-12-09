# Path model v2

This folder has the path segmentation model I trained for the headset and the two notebooks I used to train it.

## Files

- `models/mvp_path_minimal_v2.onnx` - the model to use in Unity
- `models/mvp_path_minimal_v2_explicit_pads.onnx` - same model, backup in case Barracuda has trouble importing the first one
- `HaloVision_SANPO_Prep.ipynb` - downloads and prepares the SANPO data
- `HaloVision_Segmentation_v2.ipynb` - trains v2 and exports it
- `halo_data.py`, `requirements.txt` - used by the notebooks

## What I did in the notebooks

v1 was trained only on ADE20K, which is mostly regular photos. It did fine on indoor floors but missed most outdoor paths from eye level, which is what the HoloLens camera actually sees. So for v2 I kept training v1 on eye-level walking video.

**HaloVision_SANPO_Prep.ipynb**

SANPO is a Google Research dataset of people walking around cities and parks with cameras on. I only used the head camera, since it's closest to the HoloLens view, and only the frames that people labeled by hand (6,823 frames from 91 walks). The notebook downloads each frame and its label, shrinks them to 512x288, and saves them to `data/sanpo_head/`. I kept SANPO's own train/test split, which is by walk, so the same walk never shows up in both training and testing.

**HaloVision_Segmentation_v2.ipynb**

- Labels: path is floor, rug, sidewalk, path and dirt track in ADE20K, and sidewalk, paved trail and other walkable ground in SANPO. Road, curbs and stairs are always not path, so the model never learns that road is safe. Earth and crosswalks are ignored since they could go either way.
- Training: starts from v1's weights and trains 10 epochs on a 50/50 mix of ADE20K and SANPO. 8 SANPO training walks are held out for validation, and it keeps the epoch with the best average IoU on both validation sets so it doesn't forget indoor floors.
- Results: compares v1 and v2 on the SANPO test walks. On one frame from each of 15 test walks, path IoU went from 0.20 (v1) to 0.76 (v2), with about 1.5% of non-path ground tinted.
- Export: exports to ONNX opset 9 (what Barracuda needs) and checks that the ONNX file gives the same output as PyTorch.

The model takes a 256x144 RGB image (values 0-1) named `image` and outputs `path_probability`, an 18x32 grid of path probabilities.

The datasets aren't in the repo since they're public. To run the notebooks yourself you need ADE20K (http://data.csail.mit.edu/places/ADEchallenge/ADEChallengeData2016.zip, put it in `downloads/`), v1's `path_small_minimal_best.pt` and `mvp_path_minimal.onnx` from the team Drive (put them in `checkpoints/`), and Python 3.12 with `requirements.txt` plus PyTorch 2.9.1. The prep notebook downloads SANPO on its own.

## Switching models on the headset

The model `PathSegmenter` runs is set in the scene, so you can switch between models without changing code (after the one-time change below).

1. Copy `models/mvp_path_minimal_v2.onnx` into `Headset/Assets/Models/`. Click it in Unity and check the Inspector doesn't list any unsupported layers.
2. Open `Headset/Assets/Scenes/HelloWorld.unity`, select the object with the Path Segmenter component, and drag the model into **Model Asset**.
3. To go back to the old test model, drag `path_segmenter.onnx` back into **Model Asset**.
4. Build and deploy like normal (UWP, ARM64, Release).

`PathSegmenter` reads the input size from the model, so that part works for any model. The output size is the one thing that needs a fix: right now it makes the mask texture the same size as the input, but v2 outputs an 18x32 grid. This only needs to be done once, and it still works with the old model:

In `Start()`, delete the block that creates `maskTexture` and sets `maskDisplay.texture`. In `RunModel()`, change the end to:

```csharp
Tensor output = worker.PeekOutput();
EnsureMaskTexture(output.width, output.height);
output.ToRenderTexture(maskTexture);
MaskVersion++;
```

And add:

```csharp
// Size the mask to the model's output. Bilinear filtering stretches the 32x18 grid over the view.
private void EnsureMaskTexture(int width, int height)
{
    if(maskTexture != null && maskTexture.width == width && maskTexture.height == height)
        return;

    if(maskTexture != null)
    {
        maskTexture.Release();
        Destroy(maskTexture);
    }

    maskTexture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
    maskTexture.enableRandomWrite = true;
    maskTexture.filterMode = FilterMode.Bilinear;
    maskTexture.wrapMode = TextureWrapMode.Clamp;
    maskTexture.Create();

    if(maskDisplay != null)
        maskDisplay.texture = maskTexture;
}
```

Notes:
- If the import fails or the mask looks wrong, try `mvp_path_minimal_v2_explicit_pads.onnx` instead.
- Tint where the probability is above 0.5. Raising it to 0.6 tints less road by mistake but misses a bit more path.
- In the Editor, `SensorCapture` uses the PC webcam, so you can test there before deploying.
