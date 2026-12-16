# AppleMusicDC (Rust)

Windows için saf Rust ile yazılmış, arayüz penceresi olmadan yalnızca sistem tepsisinde çalışan minimum kaynak tüketimli Apple Music → Discord Rich Presence aracı.

## Özellikler

- Ek runtime gerektirmez, tek `.exe` olarak çalışır.
- Yalnızca sistem tepsisi sağ tık menüsü: canlı durum, **Discord'da göster**, **Windows açılışında başlat** ve **Çıkış**.
- Resmi Windows WinRT SMTC ve WinHTTP üzerinden bölge/albüm/süre destekli iTunes kapak eşleştirme.
- `%APPDATA%\AppleMusicDC\settings.json` ayarları ile standart sürümle uyumlu.

## Derleme

```powershell
cargo build --release
```
