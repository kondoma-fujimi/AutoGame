using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace AutoGameApprication.FieldSearch
{
    /// <summary>見つけたポケモン 1 匹。Box は元の画像での位置。</summary>
    public sealed record FieldDetection(Rect Box, double Score, double ShinyRatio, bool LooksShiny);

    /// <summary>
    /// 学習した検出器（RF-DETR を ONNX にしたもの）で、画面のポケモンを見つけて色違いらしいかを見る。
    /// 1 つのスレッドから使う。
    /// </summary>
    public sealed class FieldDetector : IDisposable
    {
        private static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
        private static readonly float[] Deviation = [0.229f, 0.224f, 0.225f];

        private readonly InferenceSession _session;
        private readonly string _inputName;
        private readonly float[] _input;

        public FieldDetector(FieldTarget target, bool useGpu = true)
        {
            Target = target;
            (_session, Device) = Open(target.ModelPath, useGpu);
            _inputName = _session.InputMetadata.Keys.Single();
            _input = new float[3 * target.InputHeight * target.InputWidth];
        }

        public FieldTarget Target { get; }

        /// <summary>「GPU」か「CPU」。</summary>
        public string Device { get; }

        private static (InferenceSession Session, string Device) Open(string path, bool useGpu)
        {
            if (useGpu)
            {
                try
                {
                    using var options = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
                    options.AppendExecutionProvider_DML(0);
                    return (new InferenceSession(path, options), "GPU");
                }
                catch (Exception exception) when (exception is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException)
                {
                    AppLog.Write($"GPU を使えないので CPU で動かします（遅くなります）: {exception.Message}");
                }
            }

            using var cpu = new SessionOptions();
            return (new InferenceSession(path, cpu), "CPU");
        }

        public List<FieldDetection> Detect(Mat frame)
        {
            Fill(frame);
            var tensor = new DenseTensor<float>(_input, [1, 3, Target.InputHeight, Target.InputWidth]);
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);
            // dets: [1, 候補数, 4]（中心 x・y、幅、高さ。0〜1）、labels: [1, 候補数, 種類数]（シグモイドをかける前の点数）
            Tensor<float> boxes = outputs.First(output => output.Name == "dets").AsTensor<float>();
            Tensor<float> labels = outputs.First(output => output.Name == "labels").AsTensor<float>();
            var found = new List<FieldDetection>();
            var screen = new Rect(0, 0, frame.Width, frame.Height);
            for (int index = 0; index < boxes.Dimensions[1]; index++)
            {
                double score = 1 / (1 + Math.Exp(-labels[0, index, 0]));
                if (score < Target.Threshold)
                {
                    continue;
                }

                double width = boxes[0, index, 2] * frame.Width, height = boxes[0, index, 3] * frame.Height;
                var box = new Rect(
                    (int)Math.Round(boxes[0, index, 0] * frame.Width - width / 2),
                    (int)Math.Round(boxes[0, index, 1] * frame.Height - height / 2),
                    (int)Math.Round(width),
                    (int)Math.Round(height)) & screen;
                if (box.Width < 4 || box.Height < 4)
                {
                    continue;
                }

                double ratio = FieldScreen.ColorRatio(frame, box, Target.Shiny);
                bool shiny = ratio >= Target.Shiny.MinRatio &&
                    (Target.Unlike is null || FieldScreen.ColorRatio(frame, box, Target.Unlike) < ratio * Target.Unlike.MinRatio) &&
                    (Target.Around is null || FieldScreen.AroundRatio(frame, box, Target.Around) >= Target.Around.MinRatio);
                found.Add(new FieldDetection(box, score, ratio, shiny));
            }

            return found;
        }

        private void Fill(Mat frame)
        {
            using var small = new Mat();
            Cv2.Resize(frame, small, new Size(Target.InputWidth, Target.InputHeight), 0, 0, InterpolationFlags.Area);
            int count = Target.InputHeight * Target.InputWidth;
            var pixels = new byte[count * 3];
            for (int y = 0; y < Target.InputHeight; y++)
            {
                Marshal.Copy(small.Ptr(y), pixels, y * Target.InputWidth * 3, Target.InputWidth * 3);
            }

            for (int channel = 0; channel < 3; channel++)
            {
                float mean = Mean[channel] * 255, scale = 1 / (Deviation[channel] * 255);
                int source = 2 - channel; // 画像は BGR、モデルは RGB
                int offset = channel * count;
                for (int index = 0; index < count; index++)
                {
                    _input[offset + index] = (pixels[index * 3 + source] - mean) * scale;
                }
            }
        }

        public void Dispose() => _session.Dispose();
    }
}
