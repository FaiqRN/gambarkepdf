##  Before you start writing, make sure you understand the contents of this .md file, as it serves as a roadmap that should be followed and implemented step by step.

1. Phase 1 — Basic Page Operations & Export (Pure C#, Low Risk)
Using the existing PdfReader, PdfBuilder, and PdfRasterizer:
- Split PDF (from SplitPDFController.java & SplitPdfBySizeController.java):
> Split all pages into separate files, or by page range (1-3, 5, 7-10), or every N pages.
- Export PDF to Image (PDF → JPG/PNG) (from ConvertImgPDFController.java):
> Renders the selected PDF page in the list as an image file (using PdfRasterizer).
- Crop Page (from CropController.java):
> Changes the CropBox / MediaBox of a PDF page losslessly or during the build process.

2. Phase 2 — Overlay, Numbering, Metadata & Layout (Pure PDF Stream in Core.cs)
- Page Numbers (from PageNumbersController.java):
> Inserts page number text into the PDF content stream (position, standard PDF font such as Helvetica, size, format).
- Text/Image Watermark (from WatermarkController.java):
> Adds a text or image watermark with rotation, size, and transparency (ExtGState alpha).
- Edit PDF Metadata & Info (from MetadataController.java & GetInfoOnPDF.java):
> Read and rewrite the /Info dictionary (Title, Author, Subject, Keywords).
- Multi-Page Layout (N-up, e.g., 2-up / 4-up) (from MultiPageLayoutController.java):
> Combines multiple pages into a single sheet using the Form XObject (/Subtype /Form).

3. Phase 3 — Content and Image Processing
- Extract Images from a PDF (from ExtractImagesController.java):
> Retrieves a /Subtype /Image stream (DCTDecode/JPEG and FlateDecode RGB/Gray) from PdfReader.
- Advanced Compression & Grayscale (an extension of the existing PdfSettings.CompressPdf method in Core.cs).
- Flatten PDF (from FlattenController.java):
> Flatten forms and annotations into static or raster content.

4. Phase 4 — PDF Security (Requires Special Attention to Cryptography)
- Password / Encryption & Decryption of PDFs (from PasswordController.java):
> Implementation of the PDF Standard Security Handler (RC4 / AES) or decryption when reading password-protected PDFs.
- Area Redaction (Manual Redaction) (from ManualRedactionService.java):
> Permanently redacts sensitive areas.

5. Phase 5 — Features That Require an External Engine or Tool (Optional)
- Features such as Office → PDF (LibreOffice), OCR (Tesseract / Windows.Media.Ocr), HTML → PDF, and PDF/A (Ghostscript) cannot be implemented purely in Core.cs without calling external APIs or CLIs. These were separated last to ensure that the GambarKePdf application remains lightweight and portable.