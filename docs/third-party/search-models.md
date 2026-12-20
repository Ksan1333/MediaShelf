# 検索と文字起こしで入れるもの

MediaShelf はモデルを配らない（CLIP の計算の設計図〔ONNX のグラフだけ〕は同梱。表記は配布物の THIRD-PARTY-NOTICES.txt）。利用者が設定で「入れる」を押したときに、公式の置き場所から版を固定して取り、SHA-256 で確かめる。確かめた日は 2026-12-20。版・大きさ・SHA-256 は、下のコードにある。

| もの | 置き場所 | ライセンス | コード |
| --- | --- | --- | --- |
| clip-japanese-base-v2（意味で探す） | https://huggingface.co/line-corporation/clip-japanese-base-v2 | Apache-2.0 | `SemanticSearch/SemanticModels.cs` |
| whisper.cpp（文字起こし。GPU 版は NVIDIA の CUDA の部品を含む） | https://github.com/ggml-org/whisper.cpp | MIT（CUDA の部品は NVIDIA の CUDA EULA） | `Transcription/Whisper.cs` |
| Whisper large-v3・large-v3-turbo（ggml の形） | https://huggingface.co/ggerganov/whisper.cpp | MIT | 同上 |
| Silero VAD v6.2.0（声のある所を見分ける） | https://huggingface.co/ggml-org/whisper-vad | MIT | 同上 |
