"""验证移动后的 DataEnhance 导出能被 Ultralytics 加载，并可选跑一轮训练。"""
import argparse
import json
import os
import shutil
from pathlib import Path

import torch
from ultralytics import YOLO
from ultralytics.data.dataset import YOLODataset
from ultralytics.data.utils import check_det_dataset
from ultralytics.utils import USER_CONFIG_DIR
from ultralytics.utils.checks import FONT_UNICODE


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("dataset", type=Path)
    parser.add_argument("task", choices=("detect", "segment", "obb"))
    parser.add_argument("--train", action="store_true")
    args = parser.parse_args()
    root = args.dataset.resolve(strict=True)
    yaml = root / "data.yaml"
    summary = json.loads((root / "split-summary.json").read_text(encoding="utf-8"))
    # 使用本机中文字体，让验证无需下载 Ultralytics 的可选字体资源。
    local_font = Path(os.environ.get("WINDIR", "C:/Windows")) / "Fonts" / "msyh.ttc"
    if local_font.is_file():
        target = USER_CONFIG_DIR / FONT_UNICODE
        if not target.exists():
            shutil.copyfile(local_font, target)
    arial = Path(os.environ.get("WINDIR", "C:/Windows")) / "Fonts" / "arial.ttf"
    if arial.is_file() and not (USER_CONFIG_DIR / "Arial.ttf").exists():
        shutil.copyfile(arial, USER_CONFIG_DIR / "Arial.ttf")
    data = check_det_dataset(str(yaml), autodownload=False)
    assert data["names"] == {entry["id"]: entry["name"] for entry in summary["classes"]}
    for split in ("train", "val"):
        assert Path(data[split]).resolve() == root / "images" / split
        dataset = YOLODataset(img_path=data[split], data=data, task=args.task, imgsz=64,
                              augment=False, cache=False, prefix=f"{args.task} {split}: ")
        expected = summary[split]["images"]
        assert len(dataset.im_files) == len(dataset.labels) == expected
        objects = 0
        for label in dataset.labels:
            count = len(label["cls"])
            objects += count
            assert all(0 <= category < data["nc"] for category in label["cls"].reshape(-1))
            if args.task in ("segment", "obb"):
                assert len(label["segments"]) == count
        assert objects > 0
        print(f"{args.task} {split}: {expected} images, {objects} objects")
    if args.train:
        torch.set_num_threads(2)
        config = {"detect": "yolo11n.yaml", "segment": "yolo11n-seg.yaml", "obb": "yolo11n-obb.yaml"}[args.task]
        model = YOLO(config, task=args.task)
        model.train(data=str(yaml), epochs=1, imgsz=64, batch=4, device="cpu", workers=0,
                    pretrained=False, amp=False, plots=False, save=True, val=True, mosaic=0,
                    optimizer="SGD", project=str(root.parent / "training-smoke"), name=args.task, exist_ok=True)
        run = Path(model.trainer.save_dir)
        assert (run / "weights" / "last.pt").is_file()
        metrics = (run / "results.csv").read_text(encoding="utf-8").splitlines()
        assert len(metrics) == 2 and metrics[1].split(",")[0].strip() == "1"
        print(f"ONE EPOCH COMPLETED: {args.task} {run}")


if __name__ == "__main__":
    main()
