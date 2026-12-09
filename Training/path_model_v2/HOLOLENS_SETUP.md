# Putting path model v2 on the HoloLens 2

This guide puts the new path model, `models/mvp_path_minimal_v2.onnx`, into the Unity app in place of the test model `Headset/Assets/Models/path_segmenter.onnx`. You don't need Python or the training notebooks for this.

## What changed

v1 was trained only on ordinary photos (ADE20K) and missed most paths seen from eye level. v2 continued training on eye-level walking video (SANPO), which is close to what the HoloLens camera sees.

Score on 15 SANPO test frames (one from each test walk, never used in training), at a threshold of 0.5:

| | Path IoU (higher is better) | False safe: tinted but not path (lower is better) | Path missed (lower is better) |
|---|---|---|---|
| v1 | 0.20 | 0.4% | 80% |
| **v2** | **0.76** | 1.5% | 19% |

Road, curbs and stairs were always labeled "not path" in training, so the model should never tint them.

## The model file

| | Test model now in Unity (`path_segmenter.onnx`) | **v2** (`mvp_path_minimal_v2.onnx`) |
|---|---|---|
| Input | `input`, 1 × 3 × 192 × 336 | `image`, 1 × 3 × **144 × 256**, RGB, 0–1 |
| Output | `output`, 1 × 1 × 192 × 336 | `path_probability`, 1 × 1 × **18 × 32**, probability 0–1 |
| ONNX opset | 11 | 9 (the one Barracuda recommends) |
| Size | 12.9 MB | 2.3 MB, 77 layers |

- **Input:** plain 0–1 RGB. Normalization is built into the model. `SegmenterInput.shader` already re-encodes frames to sRGB, which matches the training photos.
- **Output:** one probability per 8 × 8-pixel cell. The grid is meant to be stretched over the camera view with bilinear texture filtering. That's step 3.
- **Layers:** `Add, Constant, Conv, Div, GlobalAveragePool, Mul, Relu, Sigmoid, Sub, Upsample`, all on Barracuda 3.0's supported list.
- **Fallback:** `models/mvp_path_minimal_v2_explicit_pads.onnx` is the same model with 4 padding steps kept as separate `Pad` layers. Use it only if step 2's import report complains, or the mask looks wrong (see Problems).

## Steps

Use Unity **2022.3.62f2** only. Barracuda 3.0.2 is already in the package manifest.

### 1. Make a branch

```powershell
git switch main
git pull
git switch -c feature/load-model-v2
```

If `Training/path_model_v2` isn't in `main` yet, start from its branch instead:

```powershell
git fetch
git switch feature/path-model-v2
git switch -c feature/load-model-v2
```

### 2. Import the model

1. Copy `Training/path_model_v2/models/mvp_path_minimal_v2.onnx` into `Headset/Assets/Models/`.
2. In Unity, select it in the Project window. The Inspector shows Barracuda's import report. Check that:
   - there are **no** warnings about unsupported layers;
   - the input is `image` with shape (1, 144, 256, 3) and the output is `path_probability` with shape (1, 18, 32, 1). Barracuda shows shapes as N, H, W, C.

Leave `path_segmenter.onnx` in place for now, so you can switch back to compare.

### 3. Size the mask texture from the model's output

`PathSegmenter.cs` currently creates the mask texture at the *input* size (the test model's output was the same size as its input). v2's output is a 32 × 18 grid, so make the mask texture match the output instead, with bilinear filtering doing the stretch. This works for the old test model too.

In `Headset/Assets/Scripts/Perception/PathSegmenter.cs`:

**a.** In `Start()`, delete the block that creates `maskTexture` and assigns it to `maskDisplay` (from the comment `// The wrapper's output is the same size as its input.` through `maskDisplay.texture = maskTexture;`).

**b.** In `RunModel()`, replace the last three lines with:

```csharp
        // Copy the output into the mask texture, staying on the GPU (no waiting)
        Tensor output = worker.PeekOutput();
        EnsureMaskTexture(output.width, output.height);
        output.ToRenderTexture(maskTexture);
        MaskVersion++;
```

**c.** Add this method to the class:

```csharp
    // Make the mask texture the size of the model's output (32x18 for v2).
    // Bilinear filtering stretches it smoothly over the camera view, the same way the model was scored in training.
    private void EnsureMaskTexture(int width, int height)
    {
        if(maskTexture != null && maskTexture.width == width && maskTexture.height == height)
            return;

        if(maskTexture != null)
        {
            maskTexture.Release();
            Destroy(maskTexture);
        }

        // Linear, so values written by Barracuda aren't converted when read
        maskTexture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        maskTexture.enableRandomWrite = true;
        maskTexture.filterMode = FilterMode.Bilinear;
        maskTexture.wrapMode = TextureWrapMode.Clamp;
        maskTexture.Create();

        if(maskDisplay != null)
            maskDisplay.texture = maskTexture;
    }
```

`MaskTexture` is now `null` until the first frame is processed, so anything else that reads it should check for `null`. Nothing in the repo reads it yet.

### 4. Point the scene at v2

Open `Headset/Assets/Scenes/HelloWorld.unity`, select the object with the **Path Segmenter** component, and drag `mvp_path_minimal_v2.onnx` into **Model Asset**. Save the scene.

### 5. Test in the Editor first

In the Editor, `SensorCapture` uses the PC's webcam, and Barracuda runs there too. Press Play and point the webcam at a floor, or at a phone photo of a sidewalk next to a road.

- The Console should print `PathSegmenter: model loaded, input 256x144, ...`.
- The mask (the red channel holds the path probability) should light up on floor or sidewalk, and stay dark on road and walls.
- **Check orientation** with something lopsided, such as a door frame on one side. If the mask is upside down or mirrored compared with the camera image, flip it where the mask is displayed. Don't retrain.

### 6. Build and deploy

Build as usual: UWP, IL2CPP, ARM64, **Release**, then deploy to the device from Visual Studio 2022. On the headset, look at a hallway floor and then a sidewalk beside a road.

### 7. Choose the threshold

Wherever the mask is turned into a tint, tint cells whose probability is **above 0.5**. Raising it to **0.6** tints less road by mistake but misses a little more path. The threshold lives in Unity, so it can change without retraining.

### 8. Open a pull request into `main`

Include a screenshot or photo of the headset view. If you dropped the old test model, delete `path_segmenter.onnx` and its `.meta` in the same pull request.

## Problems

| What you see | What to do |
|---|---|
| Import report lists an unsupported layer, or the import fails | Use `mvp_path_minimal_v2_explicit_pads.onnx` instead (same model, same input and output). |
| The mask is blotchy or noisy, or doesn't match a careful look at the scene | Barracuda may be handling the folded padding differently. Try the `_explicit_pads` file. |
| The mask is blocky instead of smooth | Check that `maskTexture.filterMode` is `Bilinear` (step 3c). |
| The mask is upside down or mirrored | Flip it at display time (step 5). |
| The headset's frame rate drops | Raise **Run Every N Frames** on Path Segmenter to 2 or 3. |
| Everything is tinted, or nothing is | Make sure **Model Asset** is v2, and that frames go through `SegmenterInput.shader` (assigned as **Input Shader**). |

## Expected speed

The model is small (about 0.08 billion multiply-adds per frame). Based on published Barracuda timings on the HoloLens 2, expect very roughly 15–50 ms per frame. Measure it on the device.
