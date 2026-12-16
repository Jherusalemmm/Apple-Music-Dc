# AppleMusicDC (Native AOT)

Windows için .NET 11 Native AOT ile derlenen, arayüz penceresi olmadan yalnızca sistem tepsisinde çalışan düşük kaynak tüketimli Apple Music → Discord Rich Presence aracı.

## Özellikler

- Ek .NET Runtime kurulumu gerektirmez (tek başına native `.exe`).
- Yalnızca sistem tepsisi sağ tık menüsü: canlı durum, **Discord'da göster**, **Windows açılışında başlat** ve **Çıkış**.
- iTunes Search API üzerinden bölge/albüm/süre destekli albüm kapağı eşleştirme.
- `%APPDATA%\AppleMusicDC\settings.json` ayarları ile standart sürümle uyumlu.

## Derleme

```powershell
dotnet publish AppleMusicDC.csproj -c Release -r win-x64 -o publish
```
