"""「意味で探す」のモデル（LINE ヤフーの clip-japanese-base-v2。Apache-2.0）の計算の設計図を作り、元のモデルと一致するかを確かめる。

作るのは clip-image.onnx（約 3 MB）と clip-text.onnx（約 0.4 MB）。重みは入れず、配布元の model.safetensors のどこを読むかだけを書く
（アプリは利用者が押したときに model.safetensors を公式から取り、同じフォルダーに置いて読む）。

  python -m venv v
  v/Scripts/pip install torch torchvision --index-url https://download.pytorch.org/whl/cpu
  v/Scripts/pip install transformers==4.57.6 timm onnx onnxruntime sentencepiece huggingface_hub
  v/Scripts/python tools/clip-export.py <作業フォルダー>

配布元のフォルダーの .py（モデルの形）も動かすので、アプリの中では使わない。終わったら 2 つの .onnx を src/MediaShelf.App/AiTagging/Models へ写す。
"""
import hashlib, json, struct, sys
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as ort
import torch
from huggingface_hub import snapshot_download
from onnx import numpy_helper
from transformers import AutoModel, AutoTokenizer

folder = Path(sys.argv[1]) / "m"
snapshot_download("line-corporation/clip-japanese-base-v2", local_dir=folder)
tokenizer = AutoTokenizer.from_pretrained(folder, trust_remote_code=True)
model = AutoModel.from_pretrained(folder, trust_remote_code=True).eval()


class Image(torch.nn.Module):
    def __init__(self):
        super().__init__()
        self.model = model

    def forward(self, pixels):
        return torch.nn.functional.normalize(self.model.get_image_features(pixel_values=pixels), dim=-1)


class Text(torch.nn.Module):
    def __init__(self):
        super().__init__()
        self.model = model

    def forward(self, ids, mask, positions):
        return torch.nn.functional.normalize(self.model.get_text_features(input_ids=ids, attention_mask=mask, position_ids=positions), dim=-1)


# do_constant_folding=False: 重みが計算し直されず、配布元のファイルと同じ並びのまま残る
options = dict(output_names=["vector"], opset_version=17, dynamo=False, do_constant_folding=False)
sample = tokenizer(["海に沈む夕日"])
torch.onnx.export(Image().eval(), (torch.randn(2, 3, 224, 224),), folder / "full-image.onnx", input_names=["pixels"],
                  dynamic_axes={"pixels": {0: "n"}, "vector": {0: "n"}}, **options)
names = ["ids", "mask", "positions"]
torch.onnx.export(Text().eval(), (sample["input_ids"], sample["attention_mask"], sample["position_ids"]), folder / "full-text.onnx", input_names=names,
                  dynamic_axes={k: {0: "n", 1: "length"} for k in names} | {"vector": {0: "n"}}, **options)

raw = (folder / "model.safetensors").read_bytes()
size = struct.unpack("<Q", raw[:8])[0]
weights = {}
for name, value in json.loads(raw[8:8 + size]).items():
    if name != "__metadata__":
        start, end = (8 + size + o for o in value["data_offsets"])
        weights[hashlib.sha256(raw[start:end]).digest()] = (start, end - start)
for part in ("image", "text"):
    graph = onnx.load(folder / f"full-{part}.onnx")
    own = 0
    for tensor in graph.graph.initializer:
        data = numpy_helper.to_array(tensor).tobytes()
        place = weights.get(hashlib.sha256(data).digest())
        if place is None or len(data) <= 1024:
            own += len(data)
            continue
        for field in ("float_data", "raw_data", "external_data"):
            tensor.ClearField(field)
        tensor.data_location = onnx.TensorProto.EXTERNAL
        for key, value in (("location", "model.safetensors"), ("offset", place[0]), ("length", place[1])):
            tensor.external_data.add(key=key, value=str(value))
    (folder / f"clip-{part}.onnx").write_bytes(graph.SerializeToString())
    (folder / f"full-{part}.onnx").unlink()
    print(f"clip-{part}.onnx: 配布元の重みにないもの {own:,} バイト")

# export のあと元のモデルが学習用の状態に戻ることがある（そのまま比べると、一致度が低く見える）
model.eval()
image, text = (ort.InferenceSession(folder / f"clip-{p}.onnx") for p in ("image", "text"))
lowest = 1.0
for words in ("犬", "海に沈む夕日", "雪の積もった山", "a cat on a sofa", "ＡＢＣ 花火", "夏の夜に友だちと見た、川の向こうの大きな花火"):
    e = tokenizer(words)
    with torch.no_grad():
        expected = torch.nn.functional.normalize(model.get_text_features(**e), dim=-1).numpy()
    actual = text.run(None, dict(zip(names, (e[k].numpy() for k in ("input_ids", "attention_mask", "position_ids")))))[0]
    lowest = min(lowest, float((expected * actual).sum()))
print("言葉の一致度の最小", lowest)
pixels = torch.randn(8, 3, 224, 224)
with torch.no_grad():
    expected = torch.nn.functional.normalize(model.get_image_features(pixel_values=pixels), dim=-1).numpy()
print("画像の一致度の最小", float((expected * image.run(None, {"pixels": pixels.numpy()})[0]).sum(1).min()))
for name in ("model.safetensors", "spiece.model"):
    print(name, (folder / name).stat().st_size, hashlib.sha256((folder / name).read_bytes()).hexdigest())
