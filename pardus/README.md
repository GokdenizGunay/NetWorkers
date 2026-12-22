# NetWorkers — Pardus / Pardus ETAP sürümü

Yerel ağ için sunucusuz uzaktan destek uygulamasının Pardus ve **Pardus ETAP (etkileşimli tahta)** sürümü. Tek bir `.deb` dosyasıyla kurulur, **kurulum internet gerektirmez** ve **Windows sürümüyle birlikte çalışır**: Windows bilgisayar tahtaya, tahta Windows bilgisayara destek verebilir.

## Kurulum

`dist/networkers_1.2.0_amd64.deb` dosyasını tahtaya/bilgisayara kopyalayın (USB bellek yeterli), çift tıklayıp Paket Kurucu ile kurun ya da:

```bash
sudo apt install ./networkers_1.2.0_amd64.deb
```

- Paket kendi .NET çalışma zamanını, arayüz kütüphanesini (Avalonia) ve H.264 çözücüsünü (OpenH264) içerir; **hiçbir şey indirilmez**.
- Gereken sistem kütüphaneleri (libc6 ≥ 2.34, libssl3, libx11-6, libxtst6, libxi6, libxrandr2, libxcursor1, libfontconfig1 …) masaüstü kurulu her Pardus 23/25 ve ETAP 23/25 sisteminde zaten vardır.
- ETAP'ta kurulum `etapadmin` parolasını ister. İlk kurulumda tüm hesapların (ör. `ogretmen`) masaüstüne kısayol eklenir.
- Etkin bir `ufw`/`firewalld` varsa UDP 45464 (keşif) ve TCP 45465 (oturum) portları açılır.

Kaldırma: `sudo apt remove networkers` (`purge` güvenlik duvarı kurallarını da siler).

## Özellikler (Windows sürümüyle aynı protokol)

- **Keşif:** Aynı ağdaki Windows ve Pardus cihazları birbirini otomatik görür.
- **Destek iste / Kontrol iste**, 30 sn içinde yanıtlanmayan istek düşer; durumlar (destek verir ve alır, sadece destekçi, sadece destek alıcı) her iki tarafta denetlenir.
- **Ekran:** Tahta ekranı X11 (MIT-SHM) ile yakalanır, değişmeyen ekranda ağ boşta kalır. Windows'a JPEG gider (4K tahtalarda Akıcı/Dengeli kalitede 1280/1920 genişliğe küçültülür). Windows'tan gelen H.264 (NVIDIA/Intel/AMD/yazılım kodlayıcı) gömülü OpenH264 ile çözülür.
- **Uzaktan kontrol:** XTest ile fare, tekerlek ve klavye. Tuşlar fiziksel kodlarıyla taşınır; harfi destek alanın klavye düzeni belirler (Türkçe Q/F sorunsuz). Destekçi tarafında imleç uzak ekranın üstündeyken klavye yakalanır, Alt+Tab ve Super de karşıya gider.
- **Cihaz sahibi önceliği:** Tahtanın kendi klavyesi, faresi ve **dokunmatik ekranı** (XInput2) hiç engellenmez; kullanılınca destekçinin kontrolü durur, ayarlanan süre sonra geri döner. Pardus'ta tahtada destekçinin konumunu gösteren mavi ok yoktur.
- **Ctrl+Alt+K** oturumu anında bitirir; yalnızca fiziksel klavyeden çalışır, destekçi aynı tuşlara basarsa etkisizdir.
- **Üst panel:** Kontrol destekçideyken gizlidir; cihaz sahibi klavyesine ya da faresine dokununca görünür (destekçi de görür) ve sahip bıraktıktan sonra devir süresi dolunca yeniden gizlenir. Destekçinin fare/klavye izni kapalıysa panel hep açıktır. Kırmızı *Sonlandır*, mavi *Kontrolleri göster*; ekran, klavye, fare, dosya, pano ve ses izinleri anında değişir. Ctrl+Alt+K panel gizliyken de oturumu bitirir. Destekçinin panelin ve sohbetin üstüne yaptığı tıklamalar işlenmez. Pardus'ta ekran kenarında mavi çerçeve yoktur.
- **Dosya aktarımı** iki yönde, klasörler alt klasörleriyle, sürükle-bırak; destekçi için uzak dosya gezgini (Masaüstü, Belgeler, İndirilenler, USB bellekler). Alınan dosyalar `İndirilenler/NetWorkers` klasörüne kaydedilir.
- **Pano** (metin ve resim), **ses** (PulseAudio/PipeWire; bilgisayar sesi ve mikrofon), **sohbet**.
- **Şifreleme:** ECDH + ECDSA el sıkışması, dört ayrı AES-256-GCM akışı; bağlantı kodu iki ekranda aynı görünür.

Kimlik anahtarı `~/.config/networkers/identity.key` (yalnızca kullanıcının okuyabildiği 0600 dosya), ayarlar `~/.config/networkers/settings.json` içindedir. Cihaz kodu anakart kimliğinden türetilir (kurulumda yalnızca tek yönlü özeti `/var/lib/networkers/device-seed` dosyasına yazılır); çift önyüklemeli bir bilgisayar Windows'ta ve Pardus'ta aynı kodu gösterir.

## Bilinen sınırlar

- **Wayland oturumu:** Ekran paylaşımı ve uzaktan kontrol Xorg oturumu ister (ETAP varsayılan olarak Xorg kullanır). Wayland'de uygulama uyarı gösterir; başka cihazlara bağlanmak çalışır.
- Sohbet penceresi destekçinin görüntüsünde görünmez: X11'de pencere yakalamadan çıkarılamadığı için bu alan her karede altındaki pencerelerin (XComposite) ve duvar kâğıdının görüntüsüyle yeniden çizilir. Pencere birleştiricisi kapalı bir masaüstünde alan kenar piksellerden doldurulur. Destekçi sohbete ve üst panele tıklayamaz.
- Kilit ekranı / oturum açma ekranı paylaşılamaz (uygulama kullanıcı oturumunda çalışır).
- Pardus → Windows görüntüsü H.264 yerine JPEG'dir: yerel ağda sorun olmaz, ancak çok yavaş ağlarda "Akıcı" kaliteyi seçin.
- Otomatik güncelleme yoktur (okul ağlarında internet olmayabilir); yeni sürüm yeni `.deb` ile kurulur.

## Kaynak koddan derleme

Gereksinim: .NET 10 SDK ve Python 3 (Pillow isteğe bağlı, simge boyutları için). Windows'ta da Linux'ta da çalışır; `dpkg-deb` gerekmez.

```bash
python tools/build_deb.py
```

Çıktı: `dist/networkers_<sürüm>_amd64.deb` ve SHA-256 özeti. `tools/elf_deps.py build/publish` pakete giren yerel kütüphanelerin istediği sistem kütüphanelerini ve GLIBC sürümünü listeler.

### Birlikte çalışma testleri

`tests/NetWorkers.Pardus.Interop` gerçek Windows NetWorkers kodu ile Pardus kodunu aynı süreçte, gerçek TCP ve şifrelemeyle konuşturur (Windows'ta çalışır; Windows projesi `../NetWorkers` klasöründe olmalıdır): keşif, istek/ret, rol kuralları, Windows → Pardus H.264 (gerçek donanım kodlayıcısı), Pardus → Windows JPEG, fare/klavye, cihaz sahibi önceliği, izinler, sohbet, dosya/klasör aktarımı, uzak dosya listesi.

```bash
dotnet test tests/NetWorkers.Pardus.Interop
```

Linux dışında (testler, geliştirme) X11 yerine yapay bir ekran ve olayları yalnızca kaydeden bir enjektör kullanılır; `NW_SYNTHETIC=1` Linux'ta da bunu zorlar. `--log` ayrıntılı günlüğü açar, `--instance ad` aynı makinede ikinci örnek çalıştırır, `--device-code` cihaz kodunu yazdırır.

## Lisans

MIT. OpenH264 (BSD-2), .NET, Avalonia, SkiaSharp ve diğer bileşenlerin lisansları paketteki `/usr/share/doc/networkers/copyright` dosyasındadır.
