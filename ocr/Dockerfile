# OCR sidecar (ADR "Searchable PDF successor for TIFFs"): a thin HTTP wrapper over OCRmyPDF, which drives
# Tesseract to turn a (multi-page) TIFF into a searchable PDF (page image + invisible positioned text layer).
# OCRmyPDF is MPL-2.0, Tesseract Apache-2.0, FastAPI/uvicorn MIT — all used as-is, no bundling into the Api.
# Our base (#2325, ADR 1088): Tesseract, OCRmyPDF and the Python packages are installed in base/ocr, built weekly into our
# registry; this image asks no mirror and no package index. A new digest arrives by a PR the vulnerability scan checks.
FROM ghcr.io/hebelconsulting/alcifra-base-ocr@sha256:68028c10a713370d319dac6c891b1cf32c23b6012e59148b2c7c1b1e070b497a
COPY app.py /app/app.py
COPY patchcode.py /app/patchcode.py
WORKDIR /app
EXPOSE 8080

CMD ["uvicorn", "app:app", "--host", "0.0.0.0", "--port", "8080"]
