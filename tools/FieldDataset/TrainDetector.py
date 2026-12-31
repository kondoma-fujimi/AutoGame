"""BuildDataset.py の出力で RF-DETR Small（Apache 2.0）を追加学習する。

使い方: python TrainDetector.py <データのフォルダ> <出力フォルダ> [--epochs 40]
"""
import argparse, os

os.environ.setdefault("RF_HOME", "D:/AutoGameAI/models")


def main():
    a = argparse.ArgumentParser()
    a.add_argument("data"); a.add_argument("out")
    a.add_argument("--epochs", type=int, default=40)
    a.add_argument("--size", type=int, nargs=2, default=(576, 1024), help="高さ 幅")
    a.add_argument("--batch", type=int, default=2)
    a = a.parse_args()
    from rfdetr import RFDETRSmall
    # 遠くのヘイラッシャは幅 60 ドットほどなので、標準の 512x512 より大きく読ませる
    model = RFDETRSmall(resolution=tuple(a.size))
    model.train(dataset_dir=a.data, output_dir=a.out, epochs=a.epochs, batch_size=a.batch, grad_accum_steps=4,
                multi_scale=False, num_workers=2, tensorboard=False)


if __name__ == "__main__":
    main()
