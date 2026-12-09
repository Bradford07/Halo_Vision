# Path model v2

The trained path segmentation model for the headset, and the notebooks that train it.

**Putting the model on the HoloLens? Read [HOLOLENS_SETUP.md](HOLOLENS_SETUP.md).** That needs only the `models/` folder and Unity, not Python.

## What's here

| File | What it is |
|---|---|
| `models/mvp_path_minimal_v2.onnx` | **The model for Unity.** Input `image` 1 × 3 × 144 × 256; output `path_probability` 1 × 1 × 18 × 32. Opset 9, for Barracuda 3.0.2. |
| `models/mvp_path_minimal_v2_explicit_pads.onnx` | The same model with separate `Pad` layers. A fallback in case Barracuda mishandles the first file. |
| `HOLOLENS_SETUP.md` | Step-by-step guide to loading the model in Unity and deploying it. |
| `HaloVision_SANPO_Prep.ipynb` | Downloads and prepares the SANPO eye-level walking frames (training step 1). |
| `HaloVision_Segmentation_v2.ipynb` | Trains v2 from v1, compares them, and exports the ONNX files (training step 2). |
| `halo_data.py` | Dataset code shared by the notebook's loading workers. |
| `requirements.txt` | Pinned Python packages. |

v2 continues training v1 (MobileNetV3-Small minimal backbone with an LR-ASPP head) on a 50/50 mix of ADE20K and SANPO's hand-labeled eye-level frames. Road, curbs and stairs are always "not path". Training checkpoints (`.pt`) are kept in the team Drive (`HaloVision_CS425/checkpoints`), not in Git.

## Datasets (not in the repo)

The training data isn't stored in Git: both datasets are public and add up to gigabytes. You only need them to retrain.

| Dataset | What it's used for | How to get it |
|---|---|---|
| **ADE20K** (MIT CSAIL scene parsing, `ADEChallengeData2016`) | Ordinary photos, mostly indoor floors and outdoor scenes | Download `ADEChallengeData2016.zip` (about 0.9 GB) from MIT: http://data.csail.mit.edu/places/ADEchallenge/ADEChallengeData2016.zip. Put it, still zipped, in `downloads\`. The training notebook unzips it. |
| **SANPO** (Google Research, 2023; eye-level walking video) | The headset's point of view | Nothing to download by hand: `HaloVision_SANPO_Prep.ipynb` fetches the hand-labeled head-camera frames from Google's public bucket and saves small copies in `data\sanpo_head\`. |

Retraining also needs v1's starting weights, `path_small_minimal_best.pt` and `mvp_path_minimal.onnx`, which are in the team Drive (`HaloVision_CS425/checkpoints`). Put them in `checkpoints\`.

## Retraining (only if you need a new model)

Windows PC with an NVIDIA GPU, VS Code, and about 8 GB free. Clone the repo somewhere outside OneDrive.

1. Install Python 3.12 (`winget install Python.Python.3.12`) and the VS Code **Python** and **Jupyter** extensions. Run `nvidia-smi` and check that its CUDA Version is 12.8 or higher.
2. Open this folder (`Training/path_model_v2`) in VS Code, then in **Terminal › New Terminal**:
   ```powershell
   py -3.12 -m venv .venv
   .venv\Scripts\python -m pip install --upgrade pip
   .venv\Scripts\python -m pip install torch==2.9.1 torchvision==0.24.1 --index-url https://download.pytorch.org/whl/cu128
   .venv\Scripts\python -m pip install -r requirements.txt
   ```
3. Get the files listed under Datasets: `ADEChallengeData2016.zip` into `downloads\`, and v1's two files into `checkpoints\`.
4. Open each notebook, select the **.venv** kernel, and click **Run All**: first `HaloVision_SANPO_Prep.ipynb` (about 35 minutes of downloading), then `HaloVision_Segmentation_v2.ipynb`.

`data/`, `downloads/`, `checkpoints/` and `.venv/` are ignored by Git. New ONNX files are written to `checkpoints/`. To update the model, copy them into `models/`.

| Problem | Fix |
|---|---|
| "CPU-only build" | Rerun the torch line with `--force-reinstall`. |
| "no kernel image is available" | Older GPU: reinstall torch with `cu126` in place of `cu128`. |
| "The paging file is too small" or a worker crash | Lower `NUM_WORKERS` in the v2 settings to 2 (or 0). |
| "not a virtual environment" | Select the `.venv` kernel. |
| ADE20K file count is wrong | Run the notebook again (it redoes an unfinished unzip). If it's still wrong, download the zip again. |

SANPO (Google Research, 2023) is released under a Creative Commons 4.0 license. ADE20K is from MIT CSAIL.
