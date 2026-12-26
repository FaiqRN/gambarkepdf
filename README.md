# Gambar & PDF

Aplikasi desktop Windows ringan (tanpa instalasi atau dependensi pihak ketiga) untuk mengelola, menggabungkan, dan mengonversi gambar maupun file PDF menjadi satu dokumen PDF.

## Fitur Utama

- **Gabung Banyak PDF & Gambar:** Campurkan banyak file `.pdf` dan gambar (`JPG`, `JPEG`, `PNG`, `BMP`, `GIF`, `TIFF`, `ICO`) dalam satu urutan bebas, hapus halaman tertentu, sisipkan PDF lain, atau duplikat halaman.
- **Pratinjau, Urutan, Rotasi & Crop:** Pratinjau halaman langsung di aplikasi, seret item (*drag & drop*) atau gunakan **Naik** / **Turun**, putar `90°` kiri/kanan, serta potong tepi halaman (**Potong...**).
- **Pisah PDF & Ekspor Gambar:** Pisah dokumen menjadi beberapa file PDF (**Pisah PDF...**), ekspor halaman menjadi gambar `PNG`/`JPG` (**Ekspor Gambar...**), atau ekstrak gambar asli yang tertanam di dalam PDF (**Ekstrak Gambar...**).
- **Nomor Halaman, Watermark & Metadata:** Tambahkan penomoran halaman, watermark teks/gambar, serta ubah metadata `/Info` (`Title`, `Author`, `Subject`, `Keywords`).
- **Tata Letak N-up, Kompresi & Ratakan PDF:** Gabungkan `2` hingga `16` halaman per lembar (**Tata Letak N-up...**), atur kompresi JPEG/resolusi maks dan mode *Grayscale* (**Kompresi...**), serta ratakan form/anotasi (**Ratakan PDF...** mode raster atau vektor).
- **Keamanan & Enkripsi PDF:** Lindungi PDF dengan kata sandi buka/izin dan enkripsi `RC4-128`, `AES-128`, atau `AES-256`, serta mendukung pembacaan dan pratinjau/rasterisasi PDF terenkripsi termasuk `AES-256`.
- **Redaksi Permanen:** Tutup area sensitif pada halaman (**Redaksi...**) dengan membakarnya ke raster; penyimpanan otomatis dibatalkan jika rasterisasi gagal agar konten asli tidak bocor.
- **Simpan Aman:** Mendukung penimpaan file PDF sumber secara aman menggunakan file sementara sebelum mengganti file tujuan.

## Pintasan Keyboard

| Pintasan | Aksi |
| :--- | :--- |
| `Ctrl + O` | Tambah gambar atau file PDF |
| `Ctrl + S` | Simpan sebagai PDF |
| `Ctrl + D` | Duplikat halaman terpilih |
| `Ctrl + A` | Pilih semua halaman (saat daftar aktif) |
| `Ctrl + Kiri` / `Kanan` | Putar halaman 90° ke kiri / kanan |
| `Ctrl + Atas` / `Bawah` | Pindah halaman naik / turun |
| `Delete` | Hapus halaman terpilih dari daftar (file asli aman) |
| Klik ganda item PDF | Buka file PDF asli di aplikasi pembaca PDF default |

## Struktur File

- `Program.cs` — Antarmuka Windows Forms (daftar halaman, pratinjau, *drag & drop*, kontrol toolbar).
- `Core.cs` — Pembaca struktur PDF (`PdfReader`), pengolah gambar (`ImageUtil`), dan penulis/penggabung PDF (`PdfBuilder`).
- `app.ico` — Ikon aplikasi.
- `build.bat` — Skrip kompilasi menggunakan compiler C# bawaan Windows.

## Cara Kompilasi (Build `.exe`)

Tidak perlu menginstal Visual Studio atau .NET SDK tambahan. Cukup gunakan compiler `.NET Framework 4.x` bawaan Windows:

1. Klik ganda file `build.bat`, **atau** jalankan melalui Command Prompt / PowerShell di folder proyek:
   ```bat
   build.bat
   ```
2. Hasil kompilasi akan menghasilkan file `GambarKePdf.exe`.

> **Catatan Windows 11 Smart App Control:**  
> File `.exe` hasil kompilasi lokal tidak memiliki tanda tangan digital (*Code Signing*), sehingga **Smart App Control** di Windows 11 dapat memblokirnya. Untuk distribusi publik, tandatangani `GambarKePdf.exe` menggunakan sertifikat *Code Signing* resmi sebelum dibagikan melalui **GitHub Releases**.


---

## Copyright & Usage

Copyright © 2026 Faiq Ramzy Nabigah. All rights reserved.

GambarKePdf is a proprietary software project. Its source code is publicly available for portfolio and educational viewing purposes only.

No license is granted to use, copy, modify, redistribute, or create derivative works from this source code without prior written permission from the copyright holder.

The compiled application (`GambarKePdf.exe`) may be downloaded and used for personal purposes.

For other permissions or inquiries, please contact the copyright holder.
