# Gambar & PDF

Aplikasi desktop Windows ringan (tanpa instalasi atau dependensi pihak ketiga) untuk mengelola, menggabungkan, dan mengonversi gambar maupun file PDF menjadi satu dokumen PDF.

## Fitur Utama

- **Gabung Banyak PDF:** Tambahkan lebih dari satu file `.pdf` untuk digabungkan menjadi satu dokumen.
- **Hapus & Kelola Isi PDF:** Setiap halaman PDF ditampilkan terpisah di daftar sehingga Anda dapat menghapus halaman tertentu, menyisipkan PDF lain di tengah dokumen, atau menggandakan halaman.
- **Gabung Gambar & PDF:** Campurkan file gambar (`JPG`, `JPEG`, `PNG`, `BMP`, `GIF`, `TIFF`, `ICO`) dan halaman PDF dalam satu urutan bebas.
- **Atur Urutan & Rotasi:** Seret item (*drag & drop*) atau gunakan tombol **Naik** / **Turun**, serta putar halaman (`90°` kiri/kanan).
- **Pengaturan Output Gambar:** Atur ukuran halaman (`A4`, `Letter`, atau sesuai ukuran gambar), margin, dan kualitas kompresi JPEG untuk halaman gambar, sementara halaman PDF asli dipertahankan secara *lossless*.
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
