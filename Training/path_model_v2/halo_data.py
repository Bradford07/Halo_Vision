"""Halo Vision training data: crops, color changes and the PathDataset class.

This code lives in a .py file instead of a notebook cell because, on Windows, each DataLoader
worker is a separate Python process that must import the dataset class, and a class defined
inside a notebook can't be imported. Restart the notebook's kernel after changing this file.
"""

import random

import numpy as np
import torch
from PIL import Image, ImageEnhance

# ---- Model input: the same 16:9 shape as the headset camera
INPUT_HEIGHT = 144
INPUT_WIDTH = 256
ASPECT_RATIO = INPUT_WIDTH / INPUT_HEIGHT

# ---- Training augmentation
CROP_MIN_SCALE = 0.6          # Random crops cover 60-100% of the largest 16:9 box in the photo
CROP_MAX_SCALE = 1.0
FLIP_PROBABILITY = 0.5        # Paths curve both ways, so a mirrored photo is still realistic
COLOR_JITTER_STRENGTH = 0.3   # Brightness, contrast and saturation each change by up to 30%


def largest_16x9_box(width, height):
    """Width and height of the biggest 16:9 rectangle that fits inside the photo."""
    if width / height > ASPECT_RATIO:
        # Wider than 16:9: the box uses the full height
        return round(height * ASPECT_RATIO), height
    else:
        # Narrower than 16:9 (most ADE20K photos are 4:3): the box uses the full width
        return width, round(width / ASPECT_RATIO)


def random_crop_box(width, height):
    """A random 16:9 box (left, top, right, bottom) for training."""
    max_width, max_height = largest_16x9_box(width, height)
    scale = random.uniform(CROP_MIN_SCALE, CROP_MAX_SCALE)
    box_width = round(max_width * scale)
    box_height = round(max_height * scale)
    left = random.randint(0, width - box_width)
    top = random.randint(0, height - box_height)
    return (left, top, left + box_width, top + box_height)


def center_crop_box(width, height):
    """The largest centered 16:9 box, for validation and testing."""
    box_width, box_height = largest_16x9_box(width, height)
    left = (width - box_width) // 2
    top = (height - box_height) // 2
    return (left, top, left + box_width, top + box_height)


def jitter_colors(photo):
    """Randomly change brightness, contrast and saturation by up to COLOR_JITTER_STRENGTH."""
    for enhancer in (ImageEnhance.Brightness, ImageEnhance.Contrast, ImageEnhance.Color):
        factor = random.uniform(1 - COLOR_JITTER_STRENGTH, 1 + COLOR_JITTER_STRENGTH)
        photo = enhancer(photo).enhance(factor)
    return photo


class PathDataset(torch.utils.data.Dataset):
    """Photos and their path / not path / ignore labels, sized for the model."""

    def __init__(self, pairs, lookup, augment):
        assert len(pairs) > 0, "No examples"
        self.pairs = pairs       # (photo path, label path) for each example
        self.lookup = lookup     # This dataset's class number -> our label (0, 1 or 255)
        self.augment = augment   # Random crop, flip and colors for training; centered crop otherwise

    def __len__(self):
        return len(self.pairs)

    def __getitem__(self, index):
        photo_path, label_path = self.pairs[index]
        photo = Image.open(photo_path).convert("RGB")   # A few ADE20K photos are grayscale
        class_image = Image.open(label_path)

        width, height = photo.size
        if self.augment:
            box = random_crop_box(width, height)
        else:
            box = center_crop_box(width, height)

        output_size = (INPUT_WIDTH, INPUT_HEIGHT)   # PIL sizes are (width, height)
        photo = photo.crop(box).resize(output_size, Image.Resampling.BILINEAR)
        # Nearest keeps class numbers exact: blending two classes' numbers would invent a third class
        class_image = class_image.crop(box).resize(output_size, Image.Resampling.NEAREST)

        if self.augment:
            if random.random() < FLIP_PROBABILITY:
                # Flip both together so the labels still line up with the photo
                photo = photo.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
                class_image = class_image.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
            photo = jitter_colors(photo)

        # Height x width x RGB, 0-255  ->  RGB x height x width, 0-1 (the same input Unity sends)
        image = torch.from_numpy(np.array(photo)).permute(2, 0, 1).float() / 255
        label = torch.from_numpy(self.lookup[np.array(class_image)]).long()
        return image, label
