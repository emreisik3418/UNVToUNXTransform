# UNV → UNX Dönüşüm – Web ön yüzü

Konsol uygulamasıyla **aynı dönüşüm kodunu** çalıştıran web arayüzü. Ekipteki yetkili kişiler tarayıcıdan:

- klasör seçer (SI_ID yazarak veya CMS klasör ağacından),
- **Kontrol (DryRun)** ya da **Dönüştür** başlatır, isterse kaydettikten sonra doğrulamayı açar,
- işi canlı izler (ilerleme, durum sayıları, log) ve gerekirse durdurur,
- önceki çalıştırmaların sonuçlarını filtreler, raporu (CSV/Excel), logu ve kullanılan eşleme dosyasını indirir,
- eşleme Excel'ini yükler; dosya kontrol edilir, hatasızsa etkinleştirilir, eski sürümler saklanır.

## Nasıl çalışır

| Konu | Davranış |
|---|---|
| Giriş | IIS Windows kimlik doğrulaması. Yalnızca `Web:AllowedGroups` içindeki AD gruplarının üyeleri kullanabilir. |
| SAP BO | Tüm işlemler `SapBo` bölümündeki **ortak servis hesabıyla** yapılır. İşi başlatan Windows kullanıcısı işe ve denetim kaydına yazılır. |
| Eşzamanlılık | Aynı anda **tek iş** çalışır (lisans ve WebI sunucusu yükü). Diğer kullanıcılar çalışan işi izleyebilir. |
| Durdurma | Yeni rapor açılmaz; o anda işlenen raporlar bitirilir, rapor dosyası yazılır. Yarım kalan rapor olmaz. |
| Dönüştürme onayı | "DÖNÜŞTÜR" yazılmadan başlamaz. Uygulama **yedek almaz**; önce LCMBIAR vb. ile yedek alın. |
| Ortamlar | `Environments` listesindeki her ortam (ör. PROD, TEST) ekranda seçilir. Klasör ID'leri ortama özeldir; ortam değişince seçim temizlenir. |
| Eşleme sürümü | Her çalıştırmada eşleme dosyasının istenen sürümü seçilebilir; varsayılan "etkin" sürümdür. Universe ID'leri ortama özel olduğu için doğru ortamın dosyasını seçin. |
| Klasör ağacı | Her açılışta servis hesabıyla logon → sorgu → logoff yapılır, sonuç 10 dk saklanır. |
| Kayıtlar | `DataDirectory` altında: `jobs\<iş>\` (job.json, log.txt, CSV rapor, results.json, mapping.xlsx), `mappings\`, `audit.log`. |

## Sunucuya kurulum (IIS)

1. **Sunucuya .NET 9 Hosting Bundle** kurun, ardından IIS'i yeniden başlatın (`iisreset`).
2. **Yayınlayın:** Visual Studio'da `UNVToUNXMigration.sln` → `UNVToUNXMigration.Web` → Publish → Folder. Ya da:
   ```
   dotnet publish Web\UNVToUNXMigration.Web.csproj -c Release -o C:\inetpub\UNVToUNXMigration
   ```
3. **Uygulama havuzu** (Application Pool):
   - .NET CLR version: **No Managed Code**
   - Identity: tercihen ayrı bir servis hesabı (ya da ApplicationPoolIdentity)
   - Advanced Settings → **Start Mode: AlwaysRunning**, **Idle Time-out: 0**
   - Recycling → **Regular Time Interval: 0** (zamanlı geri dönüşüm kapalı)
   - Havuz geri dönüşürse çalışan iş kesilir ve geçmişte **"Yarıda kesildi"** görünür. Bu durumda aynı klasörde Kontrol çalıştırıp kalanları görün.
4. **Site / uygulama:** fiziksel yol = yayın klasörü. Site Advanced Settings → **Preload Enabled: True**. Mümkünse **HTTPS** bağlaması kullanın.
5. **Authentication** (IIS Manager → site → Authentication): **Windows Authentication: Enabled**, **Anonymous Authentication: Disabled**. Windows Authentication kapalıysa uygulama her isteğe hata döner.
6. **Ayarlar** – yayın klasöründeki `appsettings.json`:
   ```json
   "Web": {
     "DataDirectory": "D:\\UNVToUNXMigration\\data",
     "AllowedGroups": [ "BANKA\\BO-Donusum-Ekibi" ],
     "RootFolderId": 23
   },
   "Environments": [
     { "Name": "PROD", "SapBo": { "BaseUrl": "http://BO-PROD:6405/biprws/", "UserName": "svc_bo" } },
     { "Name": "TEST", "SapBo": { "BaseUrl": "http://BO-TEST:6405/biprws/", "UserName": "svc_bo_test" } }
   ],
   "SapBo": { "AuthType": "secEnterprise", "MaxParallelism": 2, "BatchSize": 50, ... }
   ```
   `Environments` içindeki her ortam yalnızca farklı olan değerleri yazar; gerisi ortak `SapBo` bölümünden gelir. `Environments` hiç yoksa `SapBo` bölümü tek ortam ("Varsayılan") olarak kullanılır. `AllowedGroups` boşsa uygulama başlamaz.
7. **Şifre:** servis hesabı şifresini dosyaya yazmak yerine uygulama havuzunun ortam değişkeni olarak verin: IIS Manager → Configuration Editor → `system.applicationHost/applicationPools` → havuz → `environmentVariables` → her ortam için `Environments__0__SapBo__Password`, `Environments__1__SapBo__Password` (sayı, ortamın listedeki sırası; 0'dan başlar). Dosyaya yazıyorsanız `appsettings.json` NTFS iznini yöneticiler + havuz kimliğiyle sınırlayın. **Bu dosyayı repoya göndermeyin.**
8. **Klasör izni:** `DataDirectory` klasörüne havuz kimliği için **Modify** izni verin.
9. **Ağ:** sunucudan BO RESTful adresine (ör. 6405) erişim olmalı.

## İlk kullanım

1. **Eşleme dosyası** sekmesinden `DataSourceMapping.xlsx` yükleyin → kontrol → Etkinleştir.
2. Küçük bir klasörde **Kontrol (DryRun)** çalıştırın, sonuçları **Geçmiş**'te kontrol edin.
3. Sonra **Dönüştür** ve ardından aynı klasörde tekrar **Kontrol**.

## Yerelde deneme (IIS olmadan)

`ASPNETCORE_ENVIRONMENT=Development` ile çalıştırıldığında `appsettings.Development.json` içindeki `Web:DevelopmentUser` ile Windows girişi olmadan açılır. **Sunucuda Development ortamını kullanmayın.**

```
cd Web
set ASPNETCORE_ENVIRONMENT=Development
dotnet run
```
