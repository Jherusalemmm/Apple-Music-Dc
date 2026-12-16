# AppleMusicDC

Windows ve macOS'ta Apple Music'te çalan şarkıyı Discord profilinde gösterir.

## Kullanım
- **Windows (Standart Arayüz):** [Releases](https://github.com/Jherusalemmm/Apple-Music-Dc/releases/latest) sayfasından **`AppleMusicDC-Windows.exe`** indirip çalıştır *(.NET 11 Desktop Runtime gerektirir)*.
- **Windows (Native AOT — Düşük RAM, yalnızca tepsi):** **`AppleMusicDC-Windows-NativeAOT.exe`** (`native-aot` dalı, ek runtime gerektirmez).
- **Windows (Rust — Minimum kaynak, yalnızca tepsi):** **`AppleMusicDC-Windows-Rust.exe`** (`rust` dalı, ek runtime gerektirmez).
- **macOS:** **`AppleMusicDC-macOS.zip`** arşivinden çıkan `AppleMusicDC.app` uygulamasını aç *(ilk açılışta sağ tık > Aç ile onaylayıp Music iznini ver)*.

Discord masaüstü uygulamasında **Ayarlar > Etkinlik Gizliliği > Mevcut etkinliği durum mesajı olarak göster** seçeneği açık olmalıdır.

## Derleme ve Test
- **Windows (`main`):** `dotnet build -c Release`
- **Windows Testleri (`main`):** `dotnet run --project tests/AppleMusicDC.Tests/AppleMusicDC.Tests.csproj -c Release`
- **Windows (`native-aot`):** `dotnet publish -c Release -r win-x64`
- **Windows Testleri (`native-aot`):** `dotnet run --project tests/AppleMusicDC.NativeAot.Tests/AppleMusicDC.NativeAot.Tests.csproj -c Release -p:PublishAot=false`
- **Windows (`rust`):** `cargo test` && `cargo build --release`
- **macOS (`main`):** `bash macos/build-macos.sh`

## Lisans
[MIT](LICENSE)
