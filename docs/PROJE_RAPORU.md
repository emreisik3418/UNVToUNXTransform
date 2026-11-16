# UNV → UNX Dönüşüm Aracı — Proje Raporu

> Kapsam: `main` dalındaki 8 commit (28–31 Ağustos 2026), `fix/per-document-processing` dalındaki 2 commit (22 Ekim 2026) ve her iki dalın kaynak kodunun incelenmesi.
> Hazırlanma tarihi: 12 Kasım 2026
>
> **Not:** §2–§7 `main` dalını anlatır. `fix/per-document-processing` dalı akışı kökten değiştirir ve **§8**'de ayrıca ele alınmıştır. Bu dal henüz `main`'e birleştirilmemiştir. Sunucu (CMC/WIPS) tarafındaki değişiklik ve öneriler **§10**'dadır.

---

## 1. Özet

Bu proje, SAP BusinessObjects 4.3 ortamındaki Web Intelligence (WebI) raporlarının veri kaynaklarını eski **UNV** (klasik universe) formatından yeni **UNX** (Information Design Tool universe) formatına **toplu ve otomatik** olarak taşıyan bir .NET 9 konsol uygulamasıdır.

Elle yapıldığında her rapor için CMC/WebI üzerinde tek tek "Change Source" işlemi gerektiren bu iş, araç sayesinde:

1. Excel'den okunan **UNV ID → UNX ID** eşleme listesine göre,
2. Depodaki (veya belirli bir klasördeki) tüm WebI dokümanları taranarak,
3. Eşleşen her doküman önce **yedeklenip**, sonra veri kaynağı **değiştirilip kaydedilerek**

otomatik yapılmaktadır.

Geliştirme sürecinin büyük kısmı, gerçek ortamda uzun süren (saatler mertebesinde) ve binlerce doküman içeren çalıştırmalarda karşılaşılan **SAP tarafı hataların (WSR/RWI kodları)**, **bağlantı/oturum sorunlarının** ve **performans darboğazlarının** giderilmesine harcanmıştır.

| Metrik | Değer |
|---|---|
| Dil / Platform | C# / .NET 9 (konsol uygulaması) |
| Toplam kod | ~1.670 satır (24 dosya) |
| Commit sayısı | 8 (`main`) + 2 (`fix/per-document-processing`) |
| Geliştirme aralığı | 28.08.2026 – 31.08.2026, 22.10.2026 |
| Harici bağımlılıklar | ExcelDataReader, Microsoft.Extensions.* (DI, Configuration, Http) |
| Hedef API | SAP BO RESTful Web Services (`/biprws`) — `v1/cmsquery`, `raylight/v1/documents` |

---

## 2. Mimari

Uygulama klasik katmanlı bir yapıdadır; bağımlılıklar `Microsoft.Extensions.DependencyInjection` ile çözülür (`Program.cs:204`).

```
UNVToUNXTransform/
├── Program.cs                     → Akış orkestrasyonu (Faz 0 tarama, Faz 1 yedek, Faz 2 dönüşüm)
├── appsettings.json               → SAP BO bağlantı + performans + uygulama ayarları
├── Configuration/
│   ├── SapBoConfiguration.cs      → BaseUrl, kimlik bilgileri, MaxParallelism, BatchSize, Timeout, PageSize
│   └── ApplicationConfiguration.cs→ OutputDirectory, MappingFileName, SourceFolderId
├── Infrastructure/
│   ├── HttpClientWrapper.cs       → Tüm HTTP çağrıları, hata yakalama, geçici hata retry, token header
│   ├── ConsoleLogger.cs           → Renkli konsol + günlük log dosyası (Logs/Log_yyyyMMdd.txt)
│   └── SapSessionExpiredException → 401/403 durumunu üst katmana taşıyan özel exception
├── Services/
│   ├── AuthenticationService.cs   → logon/long, logoff, thread-safe re-logon
│   ├── DocumentService.cs         → CMS sorgusu, data provider tarama, kopyalama, mapping, kaydetme, oturum kapatma
│   └── ExcelMappingService.cs     → Excel'den UNV→UNX eşleme listesi okuma
└── Models/                        → CMS, Document, DataProvider, DataSourceMapping DTO'ları
```

### Katmanların sorumlulukları

| Katman | Sorumluluk |
|---|---|
| **HttpClientWrapper** | Ham HTTP. Başarısız yanıtlarda SAP'nin döndürdüğü gövdeyi loglar; 401/403'ü `SapSessionExpiredException`'a çevirir; ağ seviyesindeki geçici hataları (timeout, IO, socket) bir kez sessizce tekrar dener. |
| **AuthenticationService** | Oturum açma/kapama ve token yönetimi. Re-logon `SemaphoreSlim` ile kilitlidir; paralel görevler aynı anda birden fazla logon yapamaz. |
| **DocumentService** | İş mantığı. Her public operasyon `ExecuteWithSessionRetryAsync` ile sarılıdır: oturum düşerse otomatik yeniden giriş + tek tekrar. |
| **Program** | Fazların sırası, eşleştirme ve gruplama mantığı. |

---

## 3. Uygulama Mantığı — Uçtan Uca Akış

```
 ┌───────────────┐   ┌─────────────────┐   ┌────────────────────────────┐
 │ 1. Logon      │──▶│ 2. Excel oku    │──▶│ 3. Tarama (paralel)         │
 │ logon/long    │   │ Source UNV ID → │   │ cmsquery (sayfalı) +        │
 └───────────────┘   │ Target UNX ID   │   │ her doküman için            │
                     └─────────────────┘   │ GET .../dataproviders       │
                                           └──────────────┬─────────────┘
                                                          ▼
 ┌───────────────┐   ┌─────────────────────────┐   ┌──────────────────────┐
 │ 6. Logoff     │◀──│ 5. FAZ 2: Dönüşüm        │◀──│ 4. FAZ 1: Yedekleme   │
 │ (finally)     │   │ GET mapping planı →      │   │ POST documents?       │
 └───────────────┘   │ POST mapping planı →     │   │ sourceId=... (kopya)  │
                     │ PUT kaydet → PUT kapat   │   │ → kopyanın oturumunu  │
                     └─────────────────────────┘   │   kapat               │
                                                   └──────────────────────┘
```

### 3.1 Kimlik doğrulama (`AuthenticationService.LogonAsync`)
- `POST logon/long` ile kullanıcı adı/şifre/AuthType (`secEnterprise` vb.) gönderilir.
- Dönen `logonToken`, tüm sonraki isteklere `X-SAP-LogonToken` header'ı olarak eklenir.
- Logon'dan önce eski token header'ı **mutlaka temizlenir** (bkz. §5, commit `4b742d1`).
- Uygulama nasıl biterse bitsin `finally` bloğunda `logoff` çağrılır (`Program.cs:193`).

### 3.2 Eşleme dosyasının okunması (`ExcelMappingService.ReadMappings`)
- `ExcelDataReader` ile `.xls`/`.xlsx` otomatik algılanır, ilk sayfa okunur.
- Başlıklar büyük/küçük harf duyarsız olarak `Source UNV ID` ve `Target UNX ID` aranır; bulunamazsa 0. ve 1. sütuna düşülür.
- Source ID'si boş satırlar atlanır.

### 3.3 Tarama (`DocumentService.GetDocumentsWithUnvDataSourcesAsync`)
1. **CMS sorgusu:**
   ```sql
   SELECT SI_ID, SI_NAME, SI_CUID FROM CI_INFOOBJECTS
   WHERE SI_KIND = 'Webi' AND SI_INSTANCE = 0
     [AND SI_ANCESTOR = <SourceFolderId>]
   ```
   - `SI_INSTANCE = 0` → zamanlanmış çıktı (instance) değil, asıl dokümanlar.
   - `SI_ANCESTOR` → yalnızca belirtilen klasör ve **tüm alt klasörleri**.
   - Sonuçlar `page` / `pagesize` ile **sayfa sayfa** çekilir (kısa sayfa gelince durur).
2. **Data provider listesi:** Dokümanlar `BatchSize` (varsayılan 100) büyüklüğünde gruplara bölünür; her grup içinde `MaxParallelism` (varsayılan 10) eşzamanlı istekle `GET raylight/v1/documents/{id}/dataproviders` çağrılır.
3. Her data provider için `{DocumentId, DataProviderId, SourceUnvId = dataSourceId}` kaydı üretilir.
4. **Oturum yönetimi:** Excel'deki hiçbir UNV ID'sini kullanmayan dokümanların WebI oturumu hemen kapatılır; eşleşenlerinki Faz 1/2'de tekrar kullanılmak üzere açık bırakılır.
5. Batch içinde oturum düşerse yalnızca **başarısız olan dokümanlar** yeniden girişten sonra tekrar denenir.

### 3.4 Eşleştirme ve gruplama (`Program.cs:84-103`)
- Her data provider'ın `SourceUnvId`'si Excel listesinde aranır, bulunursa `TargetUnxId` atanır.
- Hedefi olan kayıtlar **doküman bazında** gruplanır; doküman içinde de **hedef UNX bazında** alt gruplara ayrılır. Böylece aynı hedefe giden birden fazla data provider tek mapping çağrısıyla dönüştürülür.

### 3.5 Faz 1 — Yedekleme
- Herhangi bir değişiklik yapılmadan **önce**, eşleşen her doküman için
  `POST raylight/v1/documents?sourceId={id}` ile `"<DokümanAdı>_Backup_yyyyMMdd_HHmmss"` adlı bir kopya oluşturulur.
- Yedeğin WebI oturumu hemen kapatılır (bir daha dokunulmayacağı için).
- Tüm yedekler bittikten sonra Faz 2'ye geçilir — yani dönüşüm sırasında bir hata çıksa bile her dokümanın yedeği zaten hazırdır.

### 3.6 Faz 2 — Veri kaynağı dönüşümü (`ChangeDataSourceAsync` / `TryApplyMappingAsync`)
Her (doküman, hedef UNX) grubu için:
1. `GET raylight/v1/documents/{id}/dataproviders/mappings?originDataProviderIds=..&targetDataSourceId=..` → SAP'nin **otomatik oluşturduğu eşleme planı** (JSON) alınır. Parametreler URL-encode edilir.
2. Plan **değiştirilmeden** `POST .../dataproviders/mappings` ile geri gönderilir → dönüşüm uygulanır.
3. Toplu çağrı başarısız olursa, data provider'lar **tek tek** denenir; böylece hatalı olan bir DP diğerlerini engellemez ve log'da hangi DP'nin sorunlu olduğu açıkça görünür.
4. Başarılı ise `PUT raylight/v1/documents/{id}` (`{"document":{}}`) ile kaydedilir.
5. Doküman tamamlanınca boş gövdeli `PUT` ile WebI oturumu kapatılır.

---

## 4. Konfigürasyon

```json
"SapBo": {
  "BaseUrl": "http://server:6405/biprws/",
  "UserName": "...", "Password": "...", "AuthType": "secEnterprise",
  "MaxParallelism": 10,          // Tarama sırasında eşzamanlı istek sayısı
  "BatchSize": 100,              // İlerleme raporlama/retry birimi
  "RequestTimeoutSeconds": 100,  // İstek başına HTTP timeout
  "CmsQueryPageSize": 200        // cmsquery sayfa büyüklüğü
},
"Application": {
  "OutputDirectory": ".",
  "MappingFileName": "DataSourceMapping.xlsx",
  "SourceFolderId": null         // Klasör SI_ID'si → yalnızca o klasör ağacı taranır
}
```

---

## 5. Commit Geçmişi — Neler Yaptık?

| # | Commit | Tarih | Konu | Tür |
|---|---|---|---|---|
| 1 | `8a5474a` | 28.08 | İlk sürüm + reaktif re-logon, DP bazlı fallback, yapılandırılabilir paralellik | Temel + Performans |
| 2 | `6d9cb99` | 28.08 | CMS sorgusu sayfalama, klasör filtresi, URL-encoding | Doğruluk |
| 3 | `63cf1b2` | 28.08 | WebI oturumlarını kapatma (RWI 00239) | Kaynak yönetimi |
| 4 | `a9752be` | 28.08 | **KRİTİK:** Oturum kapatmada DELETE yerine boş PUT | Veri güvenliği |
| 5 | `1eb524b` | 28.08 | Oturum kapatma için retry + sessiz loglama | Dayanıklılık |
| 6 | `4b742d1` | 30.08 | Sonsuz re-logon döngüsü düzeltmesi | Dayanıklılık |
| 7 | `1841fcd` | 30.08 | Uzun çalıştırmada timeout: connection pool geri dönüşümü + transport retry | Performans + Dayanıklılık |
| 8 | `78b6a87` | 31.08 | WSR 00400: eşleşen dokümanların oturumunu açık tutma | Doğruluk |

### 5.1 `8a5474a` — İlk sürüm
Uygulamanın temel iskeleti: logon, Excel okuma, tarama, yedekleme ve dönüşüm. Bu commit, git öncesi dönemde yapılmış ilk iyileştirmeleri de içerir:
- **Reaktif re-logon:** Önceden her batch'te koşulsuz logoff/logon yapılıyordu. Artık yalnızca sunucu 401/403 döndürdüğünde yeniden giriş yapılıyor (`ExecuteWithSessionRetryAsync`).
- **DP bazlı fallback (WSR 00101):** Toplu mapping başarısız olursa DP'ler tek tek deneniyor.
- **Yapılandırılabilir** `MaxParallelism`, `BatchSize`, `RequestTimeoutSeconds`.
- Daha önce sessizce yutulan doküman bazlı hatalar artık loglanıyor.

### 5.2 `6d9cb99` — Sayfalama, klasör filtresi, encoding
- **Sorun:** SAP `cmsquery` varsayılan olarak sadece **50 sonuç** döndürüyor ve geri kalanını sessizce kesiyordu → büyük depolarda dokümanların çoğu hiç taranmıyordu.
  **Çözüm:** `page`/`pagesize` ile tüm sayfalar dolaşılıyor.
- **Yeni özellik:** `SourceFolderId` ile `SI_ANCESTOR` filtresi — tek bir klasör ağacında pilot çalıştırma yapılabiliyor.
- **Sorun:** `"targetDatasourceId must not be null"` hatası. UNX CUID'leri `+`, `/`, `=` karakterleri içeriyor; URL'de encode edilmeden gönderildiğinde sunucu değeri bozuyordu.
  **Çözüm:** `Uri.EscapeDataString` ile encode.
- Excel'de Target UNX ID'si boşsa bozuk istek atmak yerine anlaşılır bir hata loglanıyor.

### 5.3 `63cf1b2` — WebI oturumlarını kapatma (RWI 00239)
- **Sorun:** `raylight/v1/documents/{id}/...` çağrılarının her biri WebI Processing Server'da bir oturum açıyor ve açık bırakıyordu. Binlerce dokümanlık tarama sunucunun bağlantı limitini doldurup `WSR 00999 / RWI 00239: The maximum connection limit has been reached` hatasına yol açıyordu.
- **Çözüm:** Tarama sonrası, yedekleme sonrası ve kaydetme sonrası `CloseDocumentAsync` çağrısı eklendi (bu commit'te DELETE ile).

### 5.4 `a9752be` — KRİTİK: DELETE kullanımının kaldırılması
- **Sorun:** `DELETE raylight/v1/documents/{id}` WebI RESTful SDK'da desteklenen bir işlem **değil**. İstek sunucunun genel InfoStore silme işleyicisine düşerek oturumu kapatmak yerine **CMS'teki dokümanı siliyor** gibi göründü — işlenen her dokümanda hemen ardından *"The resource of type 'Document' ... does not exist"* hatası alındı.
- **Çözüm:** SDK'nın Life Cycle Management bölümünde belgelenen yöntem kullanıldı: **boş gövdeli `PUT`**. Bu, değiştirilmemiş dokümanı kapatır, değiştirilmiş olanı kaydedip açık bırakır; **asla silmez**. Yanlışlıkla tekrar kullanılmasın diye `DeleteAsync` metodu tamamen kaldırıldı.
- README'ye, o ara sürümü çalıştırmış olanlar için CMC ve `_Backup_` kopyaları üzerinden kontrol uyarısı eklendi.

### 5.5 `1eb524b` — Oturum kapatmada retry ve sessiz loglama
- **Sorun:** Paralel batch başlarken aynı anda açılan çok sayıda bağlantı, kapatma çağrısında ara sıra geçici hatalara yol açıyor ve log'a korkutucu bir `HTTP Put Exception` yazılıyordu (oysa doküman verisi zaten başarıyla okunmuştu).
- **Çözüm:** `isBestEffort` parametresi ile genel ERROR logu bastırıldı; 300 ms bekleyip bir kez tekrar deneniyor; yine başarısızsa tek satırlık `[Non-critical]` uyarı yazılıyor (sunucu idle timeout'u oturumu zaten serbest bırakacak).

### 5.6 `4b742d1` — Sonsuz re-logon döngüsü
- **Sorun:** Token süresi dolduğunda re-logon isteği eski `X-SAP-LogonToken` header'ını hâlâ taşıyordu. SAP bunu *"Logon may not proceed because a session is already associated with this request"* diye reddediyordu; sonraki her istek sonsuza kadar yeniden giriş denemeye takılıyordu.
- **Çözüm:** `ClearAuthorizationHeader()` eklendi ve `LogonAsync` başında çağrılıyor.

### 5.7 `1841fcd` — Uzun çalıştırmada timeout'lar
- **Sorun:** ~1,5 saat sonra **tüm istekler** `HttpClient.Timeout` / aborted I/O hatası vermeye başlıyordu.
- **Kök neden:** `SocketsHttpHandler` TCP bağlantılarını varsayılan olarak süresiz havuzda tutar. Aradaki bir cihaz (firewall, load balancer, SAP Web Dispatcher) bağlantıyı sessizce kopardığında, ölü bağlantı havuzda kalıyor ve ona yönlendirilen her istek timeout'a kadar asılı kalıyordu.
- **Çözüm:**
  - `PooledConnectionLifetime = 4 dk`, `PooledConnectionIdleTimeout = 2 dk` → bağlantılar periyodik olarak yenileniyor (`Program.cs:241-242`).
  - `SendWithTransientRetryAsync`: HTTP status kodu taşımayan ağ hataları (`IOException`, `SocketException`, `TaskCanceledException`) için 2 sn bekleyip **yeni bir bağlantı üzerinden** bir kez tekrar deneme (`HttpClientWrapper.cs`).

### 5.8 `78b6a87` — WSR 00400
- **Sorun:** Tarama, data provider'larını okuduktan sonra **her** dokümanın oturumunu kapatıyordu. Faz 2'de aynı doküman ID'si üzerinden mapping GET yapıldığında `WSR 00400: The resource of type Document ... does not exist` hatası alınıyordu. Bu hata daha önce, kapatma çağrılarının çoğu geçici hatalarla sessizce başarısız olduğu için maskeleniyordu; `1eb524b`'deki retry kapatmayı güvenilir hale getirince ortaya çıktı.
- **Çözüm:** Tarama sırasında yalnızca **eşleşmeyen** dokümanların oturumu kapatılıyor; eşleşenler Faz 1/2 için açık bırakılıyor. Bunun için `GetDocumentsWithUnvDataSourcesAsync` artık hedef UNV ID kümesini parametre olarak alıyor.

---

## 6. Performans İyileştirmeleri

Tarama aşaması **CPU değil gecikme (latency) sınırlıdır**: zamanın neredeyse tamamı SAP'nin yanıtını beklemekle geçer. Bu yüzden iyileştirmelerin çoğu (a) gereksiz istekleri kaldırmaya, (b) bekleme sürelerini paralel yürütmeye ve (c) uzun çalıştırmalarda takılmaları önlemeye yöneliktir.

| # | İyileştirme | Öncesi | Sonrası | Etki |
|---|---|---|---|---|
| P1 | **Paralel data provider taraması** | Dokümanlar sırayla | `SemaphoreSlim(MaxParallelism)` ile N eşzamanlı istek | Tarama süresi yaklaşık `MaxParallelism` katı kısalır (10 → ~10x) |
| P2 | **Reaktif re-logon** | Her batch'te koşulsuz logoff + logon | Yalnızca 401/403 gelince | Batch başına 2 gereksiz round-trip ve oturum açma maliyeti ortadan kalktı |
| P3 | **Sadece başarısızları yeniden deneme** | — | Oturum düşerse batch'in tamamı değil, sadece `failedEntries` tekrar çalışır | Re-logon sonrası tekrar iş yapılmaz |
| P4 | **Thread-safe tek re-logon** | — | `_relogonLock` semaforu | 10 paralel görev aynı anda 401 alsa bile çakışan logon fırtınası oluşmaz |
| P5 | **CMS sorgusu sayfalama** | Varsayılan 50 sonuç (veri kaybı) | 200'lük sayfalar (ayarlanabilir) | Hem doğruluk (tüm dokümanlar) hem de 50'lik sayfalara göre 4x daha az sorgu |
| P6 | **Klasör kapsamlama** (`SI_ANCESTOR`) | Tüm depo | İstenen klasör ağacı | Pilot/kademeli geçişlerde taranan doküman sayısı ciddi şekilde azalır |
| P7 | **WebI oturumlarının serbest bırakılması** | Oturumlar birikip limit dolunca çalıştırma kilitleniyordu | Eşleşmeyenler anında kapanıyor | Uzun çalıştırmalar RWI 00239 ile durmuyor; WIPS üzerindeki yük azalıyor |
| P8 | **Connection pool geri dönüşümü** | Ölü TCP bağlantıları süresiz havuzda | 4 dk ömür / 2 dk idle limiti | ~1,5 saat sonra başlayan toplu timeout'lar giderildi |
| P9 | **Transport seviyesi tek retry** | Tek bir kopuk bağlantı dokümanı başarısız sayıyordu | 2 sn sonra yeni bağlantıda tekrar | Geçici ağ hataları işi düşürmüyor |
| P10 | **Hedef bazlı DP gruplama** | — | Aynı hedefe giden DP'ler tek mapping çağrısında | Doküman başına GET/POST sayısı azalır |
| P11 | **DP bazlı fallback** | Bir hatalı DP tüm dokümanı düşürüyordu | Toplu başarısızlıkta DP'ler tek tek | Kısmi başarı; yeniden çalıştırma ihtiyacı azalır |
| P12 | **Yapılandırılabilir ayarlar** | Sabit değerler | `MaxParallelism`, `BatchSize`, `RequestTimeoutSeconds`, `CmsQueryPageSize` | Sunucu kapasitesine göre kod değiştirmeden ayar |

### Ayar önerileri
- Sunucu rahatsa `MaxParallelism` 20–25'e çıkarılabilir; WIPS zorlanıyor veya RWI 00239 görülüyorsa düşürülmelidir.
- Büyük dokümanlarda timeout alınıyorsa `RequestTimeoutSeconds` artırılmalıdır. Not: transport retry nedeniyle tek bir çağrı en kötü durumda yaklaşık `2 × RequestTimeoutSeconds` sürebilir.

---

## 7. Hata Yönetimi ve Dayanıklılık Özeti

| SAP Hatası / Durum | Anlamı | Aracın davranışı |
|---|---|---|
| HTTP 401/403 | Oturum süresi doldu | Header temizlenir → re-logon → işlem bir kez tekrarlanır |
| WSR 00101 | Otomatik mapping planı reddedildi (free-hand SQL, LOV'lu prompt, hedefte olmayan obje) | DP'ler tek tek denenir; sorunlu DP ID'si loglanır |
| `targetDatasourceId must not be null` | Target ID bozuk/boş | URL-encode + boş Target için erken hata |
| WSR 00999 / RWI 00239 | WIPS bağlantı limiti doldu | Oturumlar boş PUT ile kapatılır |
| WSR 00400 | Doküman oturumu bulunamıyor | Eşleşen dokümanların oturumu tarama sonrası açık bırakılır |
| Timeout / IOException / SocketException | Kopuk bağlantı | Pool yenileme + bir kez retry |
| Herhangi bir istisna | — | `finally` bloğunda her durumda logoff |

Tüm loglar hem konsola (renkli) hem de `Logs/Log_yyyyMMdd.txt` dosyasına yazılır; SAP'nin döndürdüğü hata gövdesi her zaman loglanır.

---

## 8. `fix/per-document-processing` Dalı — Doküman Bazlı İşleme (22.10.2026)

Bu dal `main`'in son commit'inden (`78b6a87`) ayrılır ve 2 commit içerir. 15 dosyada yaklaşık 730 satır eklenip 630 satır silinmiştir. Uygulamanın akışı **"önce hepsini tara, sonra hepsini dönüştür"** modelinden **"her dokümanı baştan sona tek seferde işle"** modeline geçirilmiştir.

| Commit | Konu |
|---|---|
| `1860978` | Dokümanları tek tek işleme ile sunucu belleğinin şişmesinin önlenmesi |
| `be4183f` | Dokümanları `Unused` durumuyla kapatma; `targetDatasourceId` parametre adı düzeltmesi |

### 8.1 Çözülen sorun: WebI Processing Server bellek tükenmesi

`main`'deki akışta (§3) tarama tüm dokümanları dolaşıyor, **eşleşen her dokümanı** Faz 1/2'de kullanılmak üzere WIPS'te açık bırakıyordu (bu WSR 00400 düzeltmesinin, `78b6a87`, doğrudan sonucuydu). Birkaç yüz eşleşen raporda bu, açık dokümanların WIPS belleğini **yaklaşık bir saat içinde** tüketmesine yol açıyordu. Bu risk bu raporun ilk sürümünde de öngörülmüştü (§9, madde 2).

### 8.2 Yeni akış (`MigrationService`)

```
Excel oku ─▶ Logon ─▶ cmsquery (sayfalı) ─▶ Batch'ler (BatchSize = 50)
                                               │
                     ┌─────────────────────────┴───────────────────────┐
                     │  Her doküman için (aynı anda en fazla MaxParallelism = 2):
                     │   1. GET dataproviders      (doküman açılır)
                     │   2. Eşleşme yoksa          → NoMatch
                     │   3. DryRun ise             → WouldConvert
                     │   4. Hedef UNX başına GET + POST mapping planı
                     │   5. Bir DP bile başarısızsa → kaydetmeden çık (Failed)
                     │   6. PUT kaydet              → Converted
                     │   7. finally: PUT state="Unused" (doküman kapanır)
                     └─────────────────────────┬───────────────────────┘
                                               ▼
                         Batch arası: logoff + logon (oturum yenileme)
                                               ▼
                        Özet + MigrationReport_<zaman>.csv
```

Temel garanti: **WIPS'te aynı anda en fazla `MaxParallelism` doküman açık kalır.** Doküman açıldığı oturumda dönüştürülüp kapatıldığı için, arada kapatılıp yeniden açılmaz; dolayısıyla WSR 00400 de yapısal olarak ortadan kalkar.

### 8.3 Değişiklikler

**Mimari / akış**
- `Program.cs` sadeleşti (~165 satır azaldı). Orkestrasyon yeni `MigrationService`'e taşındı.
- Excel artık **logon'dan önce** okunuyor: dosya yoksa sunucuda boşuna oturum açılmıyor.
- Eşleme listesi `Dictionary` (büyük/küçük harf duyarsız) olarak tutuluyor. Önceki `FirstOrDefault` aramasının (her DP için O(n)) yerini O(1) arama aldı. Boş Target ID'ler ve **aynı UNV'nin iki farklı hedefe eşlenmesi** artık baştan uyarı olarak raporlanıyor.
- **Yedekleme fazı (`CopyDocumentAsync`) kaldırıldı.** Güvenlik artık "yarım dönüşümü asla kaydetme" ilkesine dayanıyor (bkz. §8.5).

**Doküman yaşam döngüsü**
- Kısmen başarısız bir dönüşüm **kaydedilmiyor**. Doküman `{"document":{"state":"Unused"}}` ile kapatılıyor ve bellekteki değişiklikler atılıyor; rapor orijinal UNV'lerinde kalıyor.
- `be4183f`: Sunucu `state: "Original"` değerini WSR 00100 ile reddettiği için tüm kapatmalar `Unused` ile yapılıyor. Ayrı bir "revert" çağrısına gerek kalmadı.
- Boş gövdeli PUT (değiştirilmiş dokümanı **kaydeder**) yalnızca değişiklik yoksa yedek kapatma yöntemi olarak kullanılıyor. Kaydedilmemiş değişiklik varsa bu yönteme düşülmüyor, hata loglanıyor.
- `ChangeDataSourceAsync` artık `bool` yerine **başarısız DP ID listesi** döndürüyor. Raporda hangi DP'lerin dönüşmediği isim isim yazılıyor.

**Kritik düzeltme: parametre adı (`be4183f`)**
- Mapping planı sorgusundaki parametre bu sunucuda `targetDatasourceId` (küçük **s**). `main`'deki `targetDataSourceId` yok sayılıyor ve WSR 00100 *"Argument targetDatasourceId must not be null"* hatası veriyordu. **Bu, `main`'in bu sunucuda dönüşüm yapamadığı anlamına gelir.** `6d9cb99`'daki URL-encoding düzeltmesi aynı hata mesajını hedefliyordu, ancak asıl neden parametre adının büyük/küçük harfiymiş.

**Oturum ve thread güvenliği**
- **Token, istek bazında gönderiliyor.** `HttpClient.DefaultRequestHeaders` paralel istekler sürerken değiştirilmeye uygun değil. Ayrıca `AddHttpClient` typed client'ı transient kaydettiği için `AuthenticationService` ve `DocumentService` **ayrı wrapper örnekleri** kullanıyordu. Token artık singleton `LogonTokenStore`'da tutuluyor ve her `HttpRequestMessage`'a ayrı ekleniyor.
- **Yalnızca HTTP 401 oturum düşmesi sayılıyor.** 403, belirli bir nesnedeki yetki hatasıdır. Bunun re-logon tetiklemesi eski oturumu ve içindeki açık dokümanları sahipsiz bırakıyordu.
- **`ReLogonAsync(failedToken)`:** Bekleyen işçi, kilidi aldığında token başka bir işçi tarafından zaten yenilenmişse yeni logon açmıyor. Re-logon öncesinde eski oturum `logoff` ile kapatılıyor.
- **Logger thread-safe:** Konsol ve dosya yazımı `lock` altında. Paralel yazımda satır kaybı ve renk karışması giderildi.

**Ağ / retry**
- **Timeout olan POST'lar tekrar gönderilmiyor** (`retryOnTimeout: false`). Mapping planı uygulayan bir POST timeout olsa bile sunucuda çalışmaya devam ediyor olabilir. Tekrar göndermek hem yükü ikiye katlar hem de değişikliği iki kez uygulayabilir. GET/PUT için retry devam ediyor.
- `HttpContent` her denemede fabrika fonksiyonuyla yeniden oluşturuluyor; gönderilmiş içerik tekrar kullanılmıyor.
- `JsonSerializerOptions` statik tek örnek oldu (her yanıtta yeniden oluşturulmuyor). Yanıt nesneleri `using` ile serbest bırakılıyor.

**Kullanılabilirlik**
- **`DryRun`:** Hiçbir şey değiştirmeden hangi dokümanların dönüşeceğini raporlar.
- **CSV raporu:** `MigrationReport_yyyyMMdd_HHmmss.csv` (UTF-8 BOM, Türkçe karakterler Excel'de düzgün görünür). Converted / Failed / Error / WouldConvert satırlarını içerir.
- **Özet istatistikleri:** taranan, eşleşmeyen, dönüşen, başarısız, hatalı ve kapatılamayan doküman sayıları.
- **Yeniden çalıştırma güvenli:** Dönüşmüş dokümanlar artık eşlenen UNV'yi kullanmadığı için otomatik atlanıyor. Yarıda kalan bir çalıştırma kaldığı yerden devam ettirilebilir.

### 8.4 Performans açısından değerlendirme

Bu dalın performans yaklaşımı `main`'den bilinçli olarak farklıdır. Hedef, **ham hız yerine sunucuyu yormadan, saatlerce kesintisiz çalışabilmektir.**

| Konu | `main` | `fix/per-document-processing` | Gerekçe |
|---|---|---|---|
| Aynı anda açık doküman | Eşleşen dokümanların **tamamı** (yüzlerce) | En fazla `MaxParallelism` (2) | WIPS bellek tüketiminin kök nedeni |
| `MaxParallelism` varsayılanı | 10 | 2 | Her işçi artık yalnızca okuma değil, ağır dönüşüm de yapıyor |
| `BatchSize` varsayılanı | 100 | 50 | Oturum yenileme noktaları daha sık |
| `RequestTimeoutSeconds` | 100 | 300 | Büyük raporlarda mapping POST'u dakikalar sürebiliyor |
| Oturum yenileme | Yalnızca 401'de (reaktif) | 401'de **+ her batch sonunda** logoff/logon | Uzun tek oturumda biriken durumdan kaçınma. Sahada "100'lük parçalarla çalıştırınca sorunsuz" gözlemine dayanıyor |
| Dönüşüm fazı | Sıralı (tek tek) | Paralel (`MaxParallelism`) | Tarama ve dönüşüm aynı işçide yapılıyor |
| Doküman başına istek | Tara: GET + PUT(kapat), sonra kopyala: POST + PUT, sonra GET/POST/PUT/PUT | GET + (eşleşirse) GET/POST + PUT kaydet + PUT kapat | Yedekleme ve "kapat-yeniden aç" turları kalktı |
| Timeout olan POST | Tekrar gönderilir | Gönderilmez | Ağır işin iki kez yapılmasını önler |
| Eşleme araması | `List.FirstOrDefault` (O(n)) | `Dictionary` (O(1)) | Büyük Excel listelerinde CPU tasarrufu |
| Logger | Kilitsiz (satır kaybı) | `lock` | Doğruluk; paralellikte dosya çakışmaları |

**Net etki:**
- **Eşleşmeyen** dokümanların taranması `main`'e göre daha yavaştır (10 yerine 2 paralel). Varsayılanlarla bu kısım kabaca 5 kat uzar.
- **Eşleşen** dokümanların uçtan uca süresi kısalır. Ayrı yedekleme turu ve doküman başına bir kopya oluşturma kalktı, dönüşüm artık paralel ve doküman yeniden açılmıyor.
- En önemlisi: çalıştırma ~1 saat sonra WIPS belleği dolup **çökmüyor**. Toplam süre, çökme ve elle yeniden başlatma maliyetiyle kıyaslandığında belirgin şekilde daha iyidir.
- Sunucu kapasitesi elveriyorsa `MaxParallelism` 3–4'e çıkarılarak tarama hızı geri kazanılabilir (WIPS bellek izlenerek).

### 8.5 Bu dal için riskler ve öneriler

1. **Yedekleme kaldırıldı.** Başarıyla kaydedilen bir dönüşüm artık kolayca geri alınamıyor (CMC sürüm geçmişi/LCM yedeği yoksa). Yarım dönüşümün kaydedilmemesi güçlü bir güvence, ancak "tamamen dönüştü ama raporlar yanlış sonuç veriyor" senaryosuna karşı koruma yok. Öneri: isteğe bağlı bir `CreateBackup` ayarı veya çalıştırmadan önce klasörün CMC/LCM ile yedeklenmesi.
2. **Kayıt sırasında oturum düşerse yanlış "Converted" raporu (olası).** `ChangeDataSourceAsync` ile `SaveDocumentAsync` arasında oturum düşerse, `SaveDocumentAsync` 401 alır, re-logon yapar ve PUT'u **yeni oturumda** tekrarlar. Mapping değişiklikleri eski oturumdaydı. Yeni oturumda doküman muhtemelen dönüştürülmemiş haliyle açılıp kaydedilir, buna rağmen sonuç `Converted` olarak raporlanır. Tekrar çalıştırma dokümanı yine yakalar (hâlâ UNV kullandığı için), yani veri kaybı yok, ama rapor yanıltıcı olur. Öneri: dokümanın işlemi ortasında oturum yenilendiyse dokümanı baştan işlemek veya kayıttan sonra DP'leri tekrar okuyup doğrulamak.
3. **Eşleşmeyen dokümanlar da açılıyor.** Data provider listesini okumak için her doküman WIPS'te açılıp kapatılıyor. Büyük depolarda zamanın çoğu dönüşmeyecek dokümanlara harcanıyor. Öneri (doğrulanması gerekir): CMS sorgusunda WebI'ların bağlı olduğu universe'leri veren `SI_UNIVERSE` özelliği ile önceden filtrelemek. Excel'deki UNV ID'leri bu değerlerle eşleşiyorsa, yalnızca aday dokümanlar açılır. Bu, tek başına en büyük hız kazanımı olabilir.
4. **Batch arası oturum yenileme ile reaktif re-logon arasındaki ödünleşim.** `main`'deki P2 iyileştirmesi kısmen geri alınmış oldu. 50 dokümanda bir yapılan logoff/logon maliyeti düşük ama sıfır değil. Ayar (`RefreshSessionAfterEachBatch`) açılıp kapatılabildiği için sorun yok; sahada hangisinin gerektiği not edilmeli.
5. **Re-logon sırasındaki diğer işçiler.** `ReLogonAsync` eski oturumu `logoff` ile kapatıyor. 401 durumunda bu oturum zaten ölü olduğundan pratikte sorun beklenmez. Yine de paralel işçinin açık dokümanının o oturumla birlikte kaybolacağı unutulmamalı (madde 2 ile aynı sınıf).
6. **README'deki önkoşul** hâlâ ".NET 8.0 SDK" diyor; proje `net9.0` hedefliyor.

### 8.6 Birleştirme önerisi

Dal, `main`'in son commit'inden ayrıldığı için **çakışmasız (fast-forward) birleştirilebilir**. Özellikle `targetDatasourceId` düzeltmesi olmadan `main` bu sunucuda dönüşüm yapamadığından, dalın `main`'e alınması önerilir. Madde 2 ve 3 sonraki iterasyonda ele alınabilir.

---

## 9. `main` İçin Tespit Edilen Riskler ve Öneriler

İnceleme sırasında `main` dalında fark edilen noktalar (öncelik sırasıyla). **✅** ile işaretlenenler `fix/per-document-processing` dalında çözülmüştür.



1. ✅ **POST isteklerinde retry ve idempotency.** `SendWithTransientRetryAsync` POST'ları da tekrar deniyor. İlk istek sunucuya ulaşıp yanıt yolda kaybolursa, doküman kopyalama (`CopyDocumentAsync`) **çift yedek** oluşturabilir; mapping POST'u da iki kez uygulanabilir. Öneri: retry'ı GET/PUT ile sınırlamak veya POST için tekrar öncesi durum kontrolü yapmak.
2. ✅ **Açık bırakılan oturumların süresi.** Eşleşen dokümanların oturumları tarama bitene kadar açık kalıyor. Tarama uzun sürerse (a) eşleşen doküman sayısı fazlaysa bağlantı limiti yine dolabilir, (b) WIPS idle timeout'u oturumu Faz 2'den önce kapatıp WSR 00400'ü geri getirebilir. Öneri: eşleşenlerin de oturumunu kapatıp Faz 1/2'de dokümanı yeniden açmak, ya da WSR 00400 alındığında dokümanı yeniden açıp tekrar denemek.
3. ✅ **Faz 1 ve Faz 2 sıralı çalışıyor.** Tarama paralel olsa da yedekleme ve dönüşüm tek tek ilerliyor. Çok sayıda eşleşen dokümanda, düşük bir paralellikle (ör. 3–5) çalıştırmak süreyi belirgin şekilde kısaltabilir.
4. ✅ **Kaydetme sıklığı.** `SaveDocumentAsync` her hedef grup için ayrı çağrılıyor; birden fazla hedef UNX'e giden dokümanlarda tek bir kayıt (tüm gruplar bittikten sonra) yeterli olabilir.
5. ➖ **Yedek başarısızsa dönüşüm devam ediyor.** `Backup failed ... Proceeding with caution` loglanıp Faz 2'de doküman yine dönüştürülüyor. Güvenlik açısından yedeği alınamayan dokümanları atlamak tercih edilebilir. *(Dalda yedekleme tamamen kaldırıldı, bkz. §8.5/1.)*
6. ✅ **Log dosyasına eşzamanlı yazma.** `ConsoleLogger` paralel görevlerden `File.AppendAllText` ile kilitsiz yazıyor; çakışmada hata sessizce yutulduğu için bazı log satırları dosyaya düşmeyebilir. Öneri: `lock` eklemek.
7. ✅ **Raporlama metni.** Sonuç mesajındaki `matchCount` doküman değil **data provider** sayısıdır (`Program.cs:180`); mesaj yanıltıcı olabilir.
8. ✅ **Dry-run modu yok.** Yalnızca tarama + eşleştirme raporu üretip hiçbir değişiklik yapmayan bir mod, prod öncesi doğrulama için faydalı olur.
9. **Kimlik bilgileri.** `appsettings.json` içinde şifre düz metin (repoda şu an yer tutucu). Gerçek değerler için ortam değişkeni veya user-secrets kullanılması önerilir.
10. **Test yok.** Eşleştirme/gruplama mantığı ve Excel okuma birim testleriyle güvence altına alınabilir.

---

## 10. Sunucu Tarafı: Yapılan Değişiklik ve Öneriler

Uygulama kodundaki iyileştirmelerin yanında SAP BO sunucusunun ayarları da çalıştırmaların kararlılığını doğrudan etkiler. Bu bölüm sunucuda yapılan değişikliği ve sonraki çalıştırmalar için sunucu tarafı önerileri içerir.

### 10.1 Yapılan değişiklik: Açık doküman timeout'unun düşürülmesi

| | |
|---|---|
| **Ayar** | WebI Processing Server'da açık kalan bir dokümanın kapatılmadan önce bekletildiği süre (CMC → Servers → Web Intelligence Processing Server → Properties → *Idle Document Timeout*) |
| **Değişiklik** | Çok yüksek olan değer düşürüldü |
| **Eski / yeni değer** | *Kayıt altına alınmadı, doldurulmalı* |

**Neden gerekliydi:** Araç bir dokümanı kapatamadığında, örneğin kapatma çağrısı başarısız olduğunda, çalıştırma çöktüğünde ya da oturum düştüğünde, doküman WIPS belleğinde bu süre boyunca açık kalır. Süre yüksekken bu "sahipsiz" dokümanlar birikiyor ve §8.1'deki bellek tükenmesini hızlandırıyordu. Süre düşürülünce sunucu bu dokümanları kendisi daha erken serbest bırakır. Kod da bu davranışa güvenir: kapatılamayan dokümanlar için loglanan uyarı, sunucunun bunları Idle Document Timeout sonunda serbest bırakacağını belirtir. Kısmen dönüştürülmüş ve kaydedilmemiş değişiklikler de bu süre sonunda **kaydedilmeden** atılır.

**Dikkat — `main` ile uyumsuzluk:** `main` dalındaki akış, eşleşen dokümanları taramadan Faz 2'ye kadar **bilerek açık bırakır** (§5.8). Timeout bu bekleme süresinden kısaysa doküman Faz 2'den önce kapanır ve WSR 00400 geri gelir (bkz. §9, madde 2). `fix/per-document-processing` dalında her doküman açıldığı anda işlenip kapatıldığı için düşük timeout sorun yaratmaz. **Düşük timeout ile yalnızca bu dal çalıştırılmalıdır.** Bu da dalın `main`'e alınması için ek bir gerekçedir (§8.6).

### 10.2 Öneriler

Öncelik sırasıyla:

1. **Değişikliği kayıt altına almak.** Eski ve yeni değer, değişiklik tarihi ve ayarın değiştirildiği WIPS örnekleri not edilmeli. Bu ayar her WIPS için ayrı tutulur; birden fazla WIPS varsa hepsinde aynı olmalıdır, aksi halde davranış isteğin düştüğü sunucuya göre değişir. Ayrıca geçiş bittikten sonra değerin eski haline dönüp dönmeyeceğine karar verilmeli; bu ayar kullanıcıların BI Launch Pad'deki açık raporlarını da etkiler.
2. **Çalıştırmadan önce sunucu tarafında yedek.** Dalda araç içi yedekleme kaldırıldı (§8.5/1). Bu yüzden hedef klasör çalıştırmadan önce LCM (Promotion Management) ile veya CMC üzerinden yedeklenmeli. Geri dönüş planının tek güvencesi budur.
3. **Ara cihazların idle timeout'unu doğrulamak.** `1841fcd`'deki timeout'lar, sunucuyla araç arasındaki bir cihazın (firewall, load balancer, Web Dispatcher) bağlantıları sessizce kesmesinden kaynaklanıyordu. Dalda `RequestTimeoutSeconds` 300 sn'ye çıkarıldı, çünkü büyük raporlarda mapping POST'u dakikalarca yanıtsız sürebilir. Ağ ekibiyle bu cihazların idle timeout değerlerinin **300 sn'nin üzerinde** olduğu teyit edilmeli. Aksi halde uzun POST'lar yarıda kesilir; araç bunları idempotent olmadıkları için tekrar göndermez ve doküman `Error` olarak raporlanır.
4. **WIPS bellek eşiklerini çalıştırma sırasında izlemek.** CMC → Servers → WIPS → *Metrics* ekranında açık doküman sayısı ve bellek kullanımı izlenmeli. Gerekirse BI Platform Monitoring'de WIPS belleği için bir watch tanımlanmalı. Bellek, *Memory Maximum Threshold* değerine yaklaşıyorsa WIPS yeni istekleri reddetmeye başlar. Bu durumda önce `MaxParallelism` düşürülmeli; eşiklerin kendisi ancak sunucunun fiziksel belleği elveriyorsa artırılmalı.
5. **Paralelliği sunucu ölçümüne göre artırmak.** WIPS belleği çalıştırma boyunca rahat kalıyorsa `MaxParallelism` 2'den 3–4'e çıkarılabilir (§8.4). Bu kademeli yapılmalı ve her artıştan sonra 4. maddedeki metrikler kontrol edilmeli. Dalda aynı anda en fazla `MaxParallelism` doküman açık kaldığından WIPS *Maximum Connections* ayarına dokunmak gerekmiyor. RWI 00239 yeniden görülürse önce önceki çalıştırmalardan kalan oturumlardan şüphelenilmeli.
6. **Çalıştırmayı düşük yüklü saatlerde yapmak.** Dönüşüm WIPS'te ağır iştir ve aynı WIPS'leri son kullanıcılar ile zamanlanmış raporlar da kullanır. Çalıştırma mesai dışına ve zamanlanmış rapor yoğunluğunun düşük olduğu saatlere planlanmalı.
7. **Çöken çalıştırmadan sonra temiz başlangıç.** Çöken bir çalıştırmanın açık bıraktığı dokümanlar timeout'a kadar bellekte kalır. Yeni çalıştırmadan önce ya timeout süresi kadar beklenmeli ya da WIPS CMC'den yeniden başlatılmalı. Yeniden başlatma bu sunucudaki kullanıcı oturumlarını da düşürür.
8. **Ayrı bir servis hesabı kullanmak.** Örnek yapılandırmada `Administrator` hesabı görünüyor. Geçiş için yalnızca hedef klasörlerde düzenleme ve hedef UNX'lerde kullanım yetkisi olan ayrı bir hesap açılmalı. Bu hem yetki riskini azaltır hem de CMC'deki oturum listesinde ve audit kayıtlarında aracın yaptığı işlemleri ayırt etmeyi kolaylaştırır. Şifre `appsettings.json` yerine ortam değişkeninde tutulmalı (§9, madde 9).
9. **Auditing ile doğrulama.** Auditing açıksa dönüşüm sonrası, değiştirilen dokümanların kayıt (save/modify) olayları aracın CSV raporuyla karşılaştırılabilir. Bu karşılaştırma, §8.5/2'deki olası yanlış "Converted" durumlarını yakalamanın sunucu tarafındaki yoludur.

### 10.3 CMC performans ayarları

Bu araçta yükün büyük kısmını üç bileşen taşır: **WIPS** dokümanları açıp dönüştürür, **APS** içindeki DSL Bridge servisi UNX'i işler, **WACS** ise REST isteklerini karşılar (port 6405). Aşağıdaki maddeler beklenen etkiye göre sıralıdır. Değerler sunucunun belleğine göre belirlenmeli; her değişiklik önce `SourceFolderId` ile seçilmiş bir pilot klasörde denenmelidir. Varsayılan değerler ve servis adları sürüme ve kuruluma göre değişebilir, bu yüzden CMC'deki gerçek ayarlarla karşılaştırılmalıdır.

1. **Trace seviyelerini düşürmek.** WIPS, APS ve WACS için *Trace Log Service → Log level* ayarının `Unspecified` ya da `Low` olduğu kontrol edilmeli. Daha önce bir hata için açılıp unutulan `High` trace, çok sayıda isteğin geldiği bir çalıştırmayı belirgin şekilde yavaşlatır ve diski doldurur. En ucuz ve en sık gözden kaçan ayar budur.
2. **DSL Bridge Service'i ayrı bir APS'e almak.** UNX işlemlerini APS içindeki *DSL Bridge Service* yürütür. Varsayılan kurulumda bu servis diğer pek çok servisle aynı APS'i, yani aynı JVM belleğini paylaşır. CMC'deki *System Configuration Wizard* ya da elle yapılacak bir bölme ile DSL Bridge'i kendi APS'ine taşıyıp *Command Line Parameters* içindeki `-Xmx` değerini artırmak, mapping işleminin hızına doğrudan etki eder. Dönüşümde en büyük kazanç muhtemelen bu adımdadır.
3. **WACS belleği.** REST istekleri WACS üzerinden geçer. Paralellik artırılacaksa WACS'in `-Xmx` değeri ve CMC'deki bellek kullanımı kontrol edilmeli. Bu, mapping POST'larının uzun sürdüğü anlarda WACS'in tıkanmamasını sağlar.
4. **WIPS kapasitesi.**
   - **Maximum Documents per User:** Araç tek bir hesapla çalıştığı için `MaxParallelism` artırılmadan önce bu limite bakılmalı. Varsayılan değer düşüktür. Limit aşılırsa paralel istekler hata alır.
   - **Ek WIPS örneği:** Sunucuda boş CPU ve bellek varsa ikinci bir WIPS eklenebilir. İstekler WIPS'ler arasında dağıtılır ve `MaxParallelism` güvenle artırılabilir. Bu durumda §10.1'deki timeout ayarı yeni WIPS'te de aynı olmalıdır.
   - **Universe Cache Maximum Size:** Dönüşüm sırasında aynı hedef UNX'ler tekrar tekrar yüklenir. Excel'deki farklı hedef UNX sayısı bu cache'ten büyükse cache boyutunu artırmak, universe'lerin tekrar tekrar yüklenmesini önler.
5. **Bellek eşikleri.** WIPS'te *Enable Memory Analysis* açık olmalı. *Memory Lower/Upper/Maximum Threshold* değerleri sunucunun fiziksel belleğine göre ayarlanmalı. Eşikler bellekten çok düşükse WIPS kaynak varken istek reddeder; çok yüksekse işletim sistemi swap'e düşer.
6. **Çalıştırma sırasında rakip yükü azaltmak.** Dönüşüm penceresinde ağır zamanlanmış raporlar ertelenebilir ya da ilgili Adaptive Job Server geçici olarak durdurulabilir. Böylece WIPS kapasitesi geçişe kalır.
7. **Temiz başlangıç.** Büyük bir çalıştırmadan hemen önce WIPS'i yeniden başlatmak, belleği sıfırdan başlatır ve önceki oturumlardan kalan dokümanları temizler. Bu işlem o sırada açık olan kullanıcı oturumlarını da düşürür.
8. **CMS tarafı (ikincil).** `cmsquery` ve doküman açma işlemleri CMS'i de kullanır. Paralellik ciddi şekilde artırılırsa CMS'in *System Database Connections Requested* değeri ve CMS veritabanının yanıt süresi izlenmeli. 2–4 paralellikte burada darboğaz beklenmez.

**Uygulama sırası:** 1, 7 ve 6 risksizdir ve hemen yapılabilir. 2 ve 3 JVM ayarı ve servis yeniden başlatma gerektirdiği için bakım penceresinde yapılmalıdır. 4 ve 5, bir pilot çalıştırmada Metrics ekranından ölçüm alındıktan sonra uygulanmalıdır.

---

## 11. Sonuç

Kısa bir sürede (4 gün, 8 commit) araç, çalışan bir prototipten gerçek bir SAP BO ortamında **saatler süren, binlerce dokümanlık** çalıştırmaları tamamlayabilen bir hale getirildi. Bunu sağlayan ana adımlar:

- **Doğruluk:** sayfalama ile eksik taramanın giderilmesi, CUID encoding, WSR 00400 düzeltmesi.
- **Veri güvenliği:** dönüşümden önce tüm dokümanların yedeklenmesi ve dokümanları silebilen DELETE çağrısının kaldırılması.
- **Kaynak yönetimi:** WebI oturumlarının doğru şekilde serbest bırakılması.
- **Dayanıklılık:** reaktif ve thread-safe re-logon, sonsuz döngü düzeltmesi, bağlantı havuzu yenileme, geçici hata retry'ları.
- **Performans:** paralel tarama, gereksiz logon'ların kaldırılması, daha büyük sayfalar, klasör kapsamlama ve yapılandırılabilir ayarlar.

Ekim ayında `fix/per-document-processing` dalıyla akış doküman bazlı işlemeye geçirildi. Bu dal:
- uzun çalıştırmalarda WIPS bellek tükenmesini ve WSR 00400'ü yapısal olarak çözdü,
- `targetDatasourceId` parametre hatasını giderdi,
- ilk incelemedeki risklerin çoğunu kapattı,
- DryRun ve CSV raporu ile operasyonu kolaylaştırdı.

Bir sonraki iterasyon için öne çıkanlar: dalın `main`'e alınması, CMS sorgusuyla önceden filtreleme (§8.5/3) ve işlem ortasında oturum düşmesinin doğru raporlanması (§8.5/2).

Sunucu tarafında WIPS'in açık doküman timeout'u düşürüldü. Bu ayar dal ile uyumludur ama `main` ile birlikte kullanılmamalıdır (§10.1). Çalıştırmadan önce yapılacaklar arasında sunucu tarafı yedek ve ara cihazların timeout değerlerinin doğrulanması öne çıkıyor (§10.2).
