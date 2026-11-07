# NetWorkers

Yerel ağ için AnyDesk tarzı uzaktan destek uygulaması. Sunucu gerekmez; aynı ağdaki cihazlar birbirini otomatik görür. Windows 10 ve Windows 11 için.

## Özellikler

- **Destek iste / Kontrol iste:** Ağdaki bir cihaza tıklayın. "Destek iste" ekranınızı karşıya açar, "Kontrol iste" karşı ekrana bağlanmanızı ister. Karşı taraf onaylamadan hiçbir bağlantı kurulmaz; 30 saniye yanıt gelmezse istek düşer.
- **Durum:** "Destek verir ve alır", "Sadece destekçi", "Sadece destek alıcı". Durum diğer cihazlara duyurulur ve isteği alan cihazda da denetlenir.
- **Gerçek zamanlı ekran:** Desktop Duplication ile yakalama, H.264 (NVENC / Quick Sync / AMF, yoksa Windows yazılım kodlayıcısı, o da yoksa JPEG). Ekran değişmezken ağ boşta kalır. Çoklu ekran seçimi ve Akıcı / Dengeli / Yüksek kalite.
- **Dosya aktarımı:** İki yönde; sürükle-bırak, klasörler alt klasörleriyle, destekçi için uzak dosya gezgini. Dosyalar `İndirilenler\NetWorkers` klasörüne kaydedilir.
- **Pano:** Metin ve resim; yönü ayarlanabilir.
- **Ses:** Bilgisayar sesi ve mikrofon; yönü ayarlanabilir. Mikrofon varsayılan olarak kapalıdır.
- **Sohbet:** Sohbet düğmesiyle açılıp kapanan, yarı saydam, hep önde duran yüzer pencere. Yeni mesajda düğme yanıp söner ve mesaj sayısı görünür. Destekçi karşının sohbet penceresini görmez, kendisininkini kullanır. Mesajlar diğer veriler gibi şifreli akıştan gider ve diske yazılmaz.
- **Şifreleme:** Her oturum dört ayrı TCP akışı kullanır; hepsi ECDH + ECDSA el sıkışması ve AES-256-GCM ile şifrelidir. AES-GCM donanım hızlandırmalı olduğu için görüntü akışını yavaşlatmaz.

### Oturum sırasında (destek alan)

- **Ctrl+Alt+K:** Oturumu anında bitirir. Yalnızca bu bilgisayarın fiziksel klavyesinden çalışır; destekçi aynı tuşlara basarsa hiçbir şey olmaz.
- **Mavi çerçeve:** Paylaşılan ekranın kenarında yumuşak geçişli çerçeve. Tıklamaları engellemez, destekçinin görüntüsüne girmez.
- **Üst panel:** Kırmızı *Sonlandır*, mavi *Kontrolleri göster*. Ekran, klavye, fare, dosya, pano ve ses izinleri anında değişir. Karar destek alan tarafta uygulanır. Panel destekçinin görüntüsünde görünmez ve destekçi ona tıklayamaz; panelin altında kalan alana tıklarsa tıklama işlemez.
- **Cihaz sahibi önceliği:** Bilgisayarın kendi klavyesi ve faresi hiçbir zaman engellenmez. Cihaz sahibi bunları kullanınca (sohbet yazmak dahil) destekçinin kontrolü durur, yalnızca ekranı izler; ayarlanan süre (varsayılan 2 sn, Ayarlar'dan 0-30 sn) giriş olmazsa kontrol kendiliğinden geri döner. Bu sırada destekçinin konumu iki tarafta da %70 opak mavi bir imleçle görünür; imleç yalnızca gösterir, hiçbir şeye tıklamaz ve kontrol destekçiye dönünce kaybolur. Destekçi kontrol ederken destek alanın paneli ve sohbeti tıklamaları altındaki pencereye geçirir; cihaz sahibi dokununca yeniden tıklanabilir olur.

### Kimlik ve giriş

NetChat 26 ile aynı cihaz kimliği kullanılır; aynı bilgisayar iki uygulamada da aynı cihaz kodunu gösterir (ör. `megacircuit#5543`). Profil dosyası ve şifre yoktur: ad `%AppData%\NetWorkers\settings.json`, kimlik anahtarı Windows hesabına bağlı (DPAPI) olarak `%AppData%\NetWorkers\identity.bin` içinde tutulur. İlk girişte ad sorulur; sonraki açılışlarda "Tekrar hoşgeldin ad" görünür.

### Güncelleme

Uygulama açılışta yeni sürüm olup olmadığını denetler; varsa sorar, indirip doğrular, kendini günceller ve yeniden başlar. Oturum sürerken soru çıkmaz, oturum bitince sorulur. Ayarlar > *Güncellemeleri denetle* ile elle de denetlenebilir.

Uygulama tek örnek çalışır: ikinci kez açılırsa çalışan örneğin penceresi öne gelir.

### Yönetici yetkisi

Uygulama her açılışta kendini yönetici olarak yeniden başlatır; UAC onayı istenir. Böylece destekçi Görev Yöneticisi gibi yönetici pencerelerini de kullanabilir ve Ctrl+Alt+K bu pencereler öndeyken de çalışır. Destekçi, izin verilen ölçüde bilgisayarda yönetici gibi işlem yapabilir ve korumalı klasörleri okuyabilir. UAC reddedilirse uygulama normal yetkiyle çalışır; o zaman yönetici pencereleri kullanılamaz.

## Bilinen sınırlar

- **UAC onayı ve kilit ekranı:** Güvenli masaüstü yakalanamaz. Görüntü durur, destekçiye bildirilir, masaüstüne dönülünce devam eder.
- **Ctrl+Alt+Del** karşı tarafa gönderilemez (Windows yalnızca sistem hizmetine izin verir).
- **Pano:** Metin ve resim taşınır; dosyalar için dosya aktarımını kullanın.
- **Windows 10 2004 öncesi** çerçeve destekçinin görüntüsünde de görünür, üst panel ise siyah bir alan olarak görünür. **Build 20348 öncesi** bilgisayar sesi yakalamada geri beslemeyi önlemek için karşıdan ses gelirken bilgisayar sesi gönderilmez.
- Kimlikler tek tek onaylı değildir; emin olmak için iki ekrandaki **bağlantı kodunu** karşılaştırın.

## Kurulum

[Releases](https://github.com/GokdenizGunay/NetWorkers/releases) sayfasından `NetWorkers.exe` dosyasını indirip çalıştırın; kurulum gerekmez. SmartScreen uyarısı çıkarsa *Ek bilgi > Yine de çalıştır*'a tıklayın. İlk açılışta Windows ağ erişimi için izin isteyebilir: diğer cihazların sizi görmesi için **özel ağlarda** izin verin (UDP 45464, TCP 45465).

## Kaynak koddan derleme

Gereksinim: .NET 10 SDK.

```bash
dotnet run --project src/NetWorkers/NetWorkers.csproj
```

Tek dosyalık sürüm:

```bash
dotnet publish src/NetWorkers/NetWorkers.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish/win-x64
```

Testler (`NW_DESKTOP_TESTS=1` gerçek masaüstünde giriş ve pano sınamalarını da açar):

```bash
dotnet test tests/NetWorkers.Tests/NetWorkers.Tests.csproj
```

Aynı bilgisayarda iki örnek çalıştırmak için: `NetWorkers.exe --instance a` ve `NetWorkers.exe --instance b`. Bu kipte fare enjeksiyonu aynı imleci oynattığı için görüntü üzerinde fare denemesi yanıltıcı olur.

## Kullanılan kütüphaneler

- [WPF-UI](https://github.com/lepoco/wpfui)
- [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows)
- [NAudio](https://github.com/naudio/NAudio)
- [CommunityToolkit.Mvvm](https://learn.microsoft.com/dotnet/communitytoolkit/mvvm/)

## Lisans

MIT, ayrıntılar için [LICENSE](LICENSE).
