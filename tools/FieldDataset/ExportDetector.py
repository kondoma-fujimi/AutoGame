"""学習した検出器を、アプリ（AutoGameApprication/FieldSearch）で読める形にする。

使い方: python ExportDetector.py <重み.pth> <出力フォルダ> --name dondozo --label ヘイラッシャ --data <データのフォルダ>
出力フォルダに dondozo.onnx と dondozo.json ができる。両方をドキュメントの AutoGame/FieldModels に置くと、アプリの一覧に出る。
--data を付けると、test の画像で元の重みと同じ結果になるかも確かめる。
"""
import argparse, glob, json, os, shutil, tempfile

os.environ.setdefault("RF_HOME", "D:/AutoGameAI/models")
import cv2
import numpy as np

MEAN = np.array([0.485, 0.456, 0.406], np.float32)
STD = np.array([0.229, 0.224, 0.225], np.float32)
# 色違いの体の色と、まわりにあるはずの色（OpenCV の HSV。ヘイラッシャは水。要らなければ around は書かない）。ポケモンを足す時は、ここにも足す
COLORS = {"dondozo": dict(shiny=dict(hueMin=20, hueMax=38, saturationMin=80, valueMin=90, minRatio=0.05),
                          around=dict(hueMin=95, hueMax=122, saturationMin=100, valueMin=0, minRatio=0.5),
                          # カジリガメの茶色い甲羅。黄色の半分以上あれば色違いとみなさない（カジリガメは 0.68 倍以上、塗り替えた色違いは 0.33 倍以下）
                          unlike=dict(hueMin=170, hueMax=9, saturationMin=90, valueMin=40, valueMax=160, minRatio=0.5))}


def detect(session, bgr, size, threshold):
    """アプリの FieldDetector と同じ手順で読む。"""
    h, w = bgr.shape[:2]
    x = cv2.resize(bgr, (size[1], size[0]), interpolation=cv2.INTER_AREA)[..., ::-1].astype(np.float32) / 255
    dets, labels = session.run(["dets", "labels"], {"input": ((x - MEAN) / STD).transpose(2, 0, 1)[None]})
    p = 1 / (1 + np.exp(-labels[0, :, 0]))
    return [((cx - bw / 2) * w, (cy - bh / 2) * h, (cx + bw / 2) * w, (cy + bh / 2) * h, s)
            for (cx, cy, bw, bh), s in zip(dets[0], p) if s >= threshold]


def main():
    a = argparse.ArgumentParser()
    a.add_argument("weights"); a.add_argument("out")
    a.add_argument("--name", required=True); a.add_argument("--label", required=True, help="アプリに出す名前")
    a.add_argument("--size", type=int, nargs=2, default=(576, 1024))
    a.add_argument("--threshold", type=float, default=0.5)
    a.add_argument("--data")
    a = a.parse_args()
    from rfdetr import RFDETRSmall
    os.makedirs(a.out, exist_ok=True)
    model = RFDETRSmall(resolution=tuple(a.size), pretrain_weights=a.weights)
    onnx = os.path.join(a.out, a.name + ".onnx")
    with tempfile.TemporaryDirectory() as t:
        model.export(output_dir=t)
        shutil.move(glob.glob(os.path.join(t, "*.onnx"))[0], onnx)
    config = dict(name=a.label, model=a.name + ".onnx", inputWidth=a.size[1], inputHeight=a.size[0], threshold=a.threshold, **COLORS[a.name])
    json.dump(config, open(os.path.join(a.out, a.name + ".json"), "w", encoding="utf-8"), ensure_ascii=False, indent=2)
    print(onnx, os.path.getsize(onnx) // 1000000, "MB")
    if not a.data:
        return
    import onnxruntime
    from EvalDetector import iou, load
    session = onnxruntime.InferenceSession(onnx, providers=["CPUExecutionProvider"])
    same = only = extra = 0; gap = []
    for _, path, _ in load(a.data, "test"):
        bgr = cv2.imread(path)
        d = model.predict(bgr[..., ::-1].copy(), threshold=a.threshold)
        left = detect(session, bgr, a.size, a.threshold)
        for box, s in zip(d.xyxy, d.confidence):
            best = max(left, key=lambda b: iou(box, b), default=None)
            if best is not None and iou(box, best) > 0.8:
                same += 1; gap.append(abs(best[4] - float(s))); left.remove(best)
            else:
                only += 1
        extra += len(left)
    print(f"元の重みと同じ {same}、元だけ {only}、変換後だけ {extra}、点数の差 最大 {max(gap, default=0):.3f}")


if __name__ == "__main__":
    main()
