# NetWorkers

Yerel ağ için AnyDesk tarzı uzaktan destek uygulaması. Sunucu gerekmez; aynı ağdaki cihazlar birbirini otomatik görür. Windows 10, Windows 11 ve Pardus için.

## Kurulum

[Releases](https://github.com/GokdenizGunay/NetWorkers/releases) sayfasından indirin:

- **Windows:** `NetWorkers-Kurulum.exe` dosyasını açıp *Kur*'a basın. Windows bir kez onay ister. SmartScreen uyarısı çıkarsa *Ek bilgi > Yine de çalıştır*'a tıklayın.
- **Pardus / ETAP:** `networkers_1.2.0_amd64.deb` dosyasını çift tıklayıp kurun. Ayrıntılar [pardus](pardus/README.md) klasöründe.

Cihazların birbirini görmesi için ağın Windows'ta **özel ağ** olması gerekir.

Aynı dosya güncelleme, onarma ve kaldırma için de kullanılır. NetWorkers'ı Windows Ayarları > *Yüklü uygulamalar*'dan da kaldırabilirsiniz. Kaldırırken *Ayarları da kaldır* işaretliyse adınız ve cihaz kimliğiniz de silinir; alınan dosyalara dokunulmaz.

## Özellikler

- **Destek iste / Kontrol iste:** Ağdaki bir cihaza tıklayın. "Destek iste" ekranınızı karşıya açar, "Kontrol iste" karşı ekrana bağlanmanızı ister. Karşı taraf onaylamadan hiçbir bağlantı kurulmaz; 30 saniye yanıt gelmezse istek düşer.
- **Durum:** "Destek verir ve alır", "Sadece destekçi", "Sadece destek alıcı". Durum diğer cihazlara duyurulur ve isteği alan cihazda da denetlenir.
- **Gerçek zamanlı ekran:** Desktop Duplication ile yakalama, H.264 (NVENC / Quick Sync / AMF, yoksa Windows yazılım kodlayıcısı, o da yoksa JPEG). Ekran değişmezken ağ boşta kalır. Çoklu ekran seçimi ve Akıcı / Dengeli / Yüksek kalite.
- **Dosya aktarımı:** İki yönde; sürükle-bırak, klasörler alt klasörleriyle, destekçi için uzak dosya gezgini. Destekçi gönderirken dosyanın karşı cihazda nereye konacağını seçer. Karşı cihaz bunu desteklemiyorsa ya da fare izni kapalıysa dosya varsayılan klasöre gider (Windows'ta 1.3.0'dan itibaren `İndirilenler`).
- **Pano:** Metin ve resim; yönü ayarlanabilir.
- **Ses:** Bilgisayar sesi ve mikrofon; yönü ayarlanabilir. Mikrofon varsayılan olarak kapalıdır.
- **Sohbet:** Sohbet düğmesiyle açılıp kapanan, yarı saydam, hep önde duran yüzer pencere. Yeni mesajda düğme yanıp söner ve mesaj sayısı görünür. Destekçi karşının sohbet penceresini görmez, kendisininkini kullanır. Mesajlar diğer veriler gibi şifreli akıştan gider ve diske yazılmaz.
- **Şifreleme:** Her oturum dört ayrı TCP akışı kullanır; hepsi ECDH + ECDSA el sıkışması ve AES-256-GCM ile şifrelidir. AES-GCM donanım hızlandırmalı olduğu için görüntü akışını yavaşlatmaz.

### Oturum sırasında (destek alan)

- **Ctrl+Alt+K:** Oturumu anında bitirir. Yalnızca bu bilgisayarın fiziksel klavyesinden çalışır; destekçi aynı tuşlara basarsa hiçbir şey olmaz.
- **Mavi çerçeve ve ışıma:** Kontrol destekçideyken ekranın kenarında ve üst panelin çevresinde görünür, siz kullanırken kaybolur. Tıklamaları engellemez, destekçinin görüntüsüne girmez.
- **Üst panel:** *Sonlandır* ve *Kontrolleri göster*. Yeşil nokta kontrolün destekçide, gri nokta sizde olduğunu gösterir. Alınan dosyalar panelde listelenir. Ekran, klavye, fare, dosya, pano ve ses izinleri anında değişir. Karar destek alan tarafta uygulanır. Panel destekçinin görüntüsünde görünmez ve destekçi ona tıklayamaz; panelin altında kalan alana tıklarsa tıklama işlemez.
- **Güvenli Masaüstüne Erişim:** Açıkken (varsayılan) destekçi yönetici onayı (UAC), kilit ve Ctrl+Alt+Del ekranlarını da görür ve kullanır. Yalnızca siz, bu bilgisayarın faresiyle açabilirsiniz. Önceliğiniz ve oturumu sonlandırma bu ekranlarda da çalışır.
- **Cihaz sahibi önceliği:** Bilgisayarın kendi klavyesi ve faresi hiçbir zaman engellenmez. Cihaz sahibi bunları kullanınca (sohbet yazmak dahil) destekçinin kontrolü durur, yalnızca ekranı izler; ayarlanan süre (varsayılan 2 sn, Ayarlar'dan 0-30 sn) giriş olmazsa kontrol kendiliğinden geri döner. Bu sırada destekçinin konumu iki tarafta da %70 opak mavi bir imleçle görünür; imleç yalnızca gösterir, hiçbir şeye tıklamaz ve kontrol destekçiye dönünce kaybolur. Destekçi kontrol ederken destek alanın paneli ve sohbeti tıklamaları altındaki pencereye geçirir; cihaz sahibi dokununca yeniden tıklanabilir olur.

### Kimlik ve giriş

NetChat 26 ile aynı cihaz kimliği kullanılır; aynı bilgisayar iki uygulamada da aynı cihaz kodunu gösterir (ör. `Megacircuit#5543`). Profil dosyası ve şifre yoktur: ad `%AppData%\NetWorkers\settings.json`, kimlik anahtarı Windows hesabına bağlı (DPAPI) olarak `%AppData%\NetWorkers\identity.bin` içinde tutulur. İlk girişte ad sorulur; sonraki açılışlarda "Tekrar hoşgeldin ad" görünür.

### Güncelleme

NetWorkers açılışta yeni sürüm olup olmadığına bakar ve sorar. Oturum sürerken sormaz. *Ayarlar > Güncellemeleri denetle* ile de bakabilirsiniz.

- 1.3.0'dan sonraki güncellemeler onay istemeden kurulur. Yeni sürüm açılmazsa eskisi geri gelir.
- 1.0.0, 1.1.0 ve 1.2.0 kendi güncelleme düğmesiyle 1.3.0'a geçer; açılan kurulum penceresinde *Kur*'a basmanız gerekir. Ayarlarınız korunur.
- Pardus sürümü kendini güncellemez; yeni `.deb` dosyasını kurun.

### Yönetici yetkisi

NetWorkers normal yetkiyle açılır ve onay penceresi göstermez. Kurulumla gelen küçük bir hizmet, yalnızca sizin onayladığınız oturum sürerken destekçinin yönetici pencerelerini ve güvenli ekranları kullanmasını sağlar. Oturum bitince bu yardımcı kapanır.

- Bağlantı onayını hizmetin kendi penceresi sorar. Bu pencere yalnızca gerçek fare ve klavyeyle yanıtlanabilir; başka bir program ya da destekçi onay veremez.
- Kimse yokken bağlanılamaz: her oturum o an cihazın başındaki kişinin onayını ister.
- Güncellemeyi hizmet kendisi indirir ve doğrular; başka bir program ona dosya kurduramaz.
- Destekçi, izin verdiğiniz sürece bilgisayarda yönetici gibi işlem yapabilir. Yalnızca güvendiğiniz kişileri onaylayın.

## Bilinen sınırlar

- **Güvenli ekranlar** yalnızca destek alan cihazda Windows için 1.3.0 veya üstü kuruluysa kullanılabilir.
- **Ctrl+Alt+Del** gönderilirken Windows'un `SoftwareSASGeneration` ilkesi çok kısa süre açılır ve eski hâline döndürülür.
- **Bilgisayarda zaten zararlı bir program varsa** ve siz bir oturumu onayladıysanız, bu program oturumdaki görüntüyü ve sohbeti görebilir ya da kapattığınız güvenli ekran iznini panele yaptığınız bir tıklamadan yararlanarak açabilir.
- Kurulum dosyası dijital olarak imzalı değildir. Yalnızca bu sayfadan indirin.
- **Pano:** Metin ve resim taşınır; dosyalar için dosya aktarımını kullanın.
- **Windows 10 2004 öncesi** çerçeve destekçinin görüntüsünde de görünür, üst panel ise siyah bir alan olarak görünür. **Build 20348 öncesi** bilgisayar sesi yakalamada geri beslemeyi önlemek için karşıdan ses gelirken bilgisayar sesi gönderilmez.
- Kimlikler tek tek onaylı değildir; emin olmak için iki ekrandaki **bağlantı kodunu** karşılaştırın.

## Kaynak koddan derleme

Gereksinim: .NET 10 SDK.

```bash
dotnet run --project src/NetWorkers/NetWorkers.csproj
```

Kurulum dosyası (`publish\NetWorkers-Kurulum.exe`; Visual Studio'nun C++ masaüstü araçları da gerekir):

```powershell
powershell -ExecutionPolicy Bypass -File tools/build.ps1 -Version 1.3.0
```

Klasörler: `src/NetWorkers` uygulama, `src/NetWorkers.Service` hizmet ve oturum yardımcısı, `src/NetWorkers.Setup` kurulum, `pardus` Pardus sürümü. Pardus'un birlikte çalışma testleri Windows projesini yan klasörde arar; çalıştırmak için `pardus` klasörünü `NetWorkers` klasörünün yanına kopyalayın.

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
