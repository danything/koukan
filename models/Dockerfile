# 留守電と FAX を文字にするモデル (ghcr.io/danything/koukan-models)。中身はモデルとライセンスのファイルだけ。
# chart が koukan の Pod に image volume で /models に付ける (docs/architecture.md の「文字起こし」)。
# 版を上げるときは、URL の版と sha256 をまとめて直す (Renovate は上げない)
#
#   docker build -t koukan-models models
FROM scratch

# 留守電: ReazonSpeech の reazonspeech-k2-v2 の int8 (Apache-2.0)。版は Hugging Face のコミット
ARG REAZONSPEECH=https://huggingface.co/reazon-research/reazonspeech-k2-v2/resolve/291488c8151be24d7da4bf7af26e533fad96e407
ADD --chmod=644 --checksum=sha256:2c7bd08a8a99f9ddd0d9e458456577b1f6279214e51426f114f9eced44c54e1d ${REAZONSPEECH}/encoder-epoch-99-avg-1.int8.onnx /reazonspeech-k2-v2/
ADD --chmod=644 --checksum=sha256:8f0bff94d38797b03b762634ed03211a8e303d06cc4603cdd0cf4199d6eb1485 ${REAZONSPEECH}/decoder-epoch-99-avg-1.int8.onnx /reazonspeech-k2-v2/
ADD --chmod=644 --checksum=sha256:49cc7ea1d3d35a40a27442db5e89996da64bf0e683a903dce76e99e57a12e4de ${REAZONSPEECH}/joiner-epoch-99-avg-1.int8.onnx /reazonspeech-k2-v2/
ADD --chmod=644 --checksum=sha256:2c3ac659818a48a0c04010e0593bbc4d7c8a24a054340b01131499c05fd52def ${REAZONSPEECH}/tokens.txt /reazonspeech-k2-v2/
ADD --chmod=644 --checksum=sha256:7debad4c9430f3310ad6d119fce385787c1c19f3ebc0cabe685a48dbe72a4de0 ${REAZONSPEECH}/README.md /licenses/reazonspeech-k2-v2/

# 声の区間: silero VAD (MIT)。sherpa-onnx が配る ONNX
ADD --chmod=644 --checksum=sha256:9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6 https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx /
ADD --chmod=644 --checksum=sha256:2e63e9a38b6e8fc0c7bc37ce174caca1862870856c6daf5697cfb785e925520b https://raw.githubusercontent.com/snakers4/silero-vad/v4.0/LICENSE /licenses/silero-vad/

# FAX: PP-OCRv6 small の検出と認識 (PaddleOCR 3.7、Apache-2.0)。RapidOCR が配る ONNX
ARG RAPIDOCR=https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6
ADD --chmod=644 --checksum=sha256:090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f ${RAPIDOCR}/det/PP-OCRv6_det_small.onnx /ppocr/
ADD --chmod=644 --checksum=sha256:6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884 ${RAPIDOCR}/rec/PP-OCRv6_rec_small.onnx /ppocr/
ADD --chmod=644 --checksum=sha256:3840c5c0c61c294264d2dd77b8777be6ddd90121ef4e0e64abcd22edea581d6e https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/v3.7.0/LICENSE /licenses/paddleocr/
ADD --chmod=644 --checksum=sha256:3e0af25fdd06aa9586ae97adb00ea927ebe5a3805ac77d2d3a81ce5f55693333 https://raw.githubusercontent.com/RapidAI/RapidOCR/v3.10.1/LICENSE /licenses/rapidocr/

# ReazonSpeech の README は許諾の名前だけなので、Apache-2.0 の本文も入れる
ADD --chmod=644 --checksum=sha256:cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30 https://www.apache.org/licenses/LICENSE-2.0.txt /licenses/reazonspeech-k2-v2/

# 中身はファイルだけで、Pod の image volume は USER を見ない。root で動かさない印 (Trivy DS-0002)。
# ファイルは 644・ディレクトリは 755 なので、koukan (uid 1000) から読める
USER 65532:65532
