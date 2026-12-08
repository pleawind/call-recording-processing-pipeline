# CallPipeline – Geliştirme Notları

> Projenin adım adım nasıl geliştirildiğini anlatan geliştirme günlüğü: ne yapıldı, **neden** yapıldı,
> yolda neler ters gitti ve nasıl düzeltildi. İlk plan için [`yol-haritasi.md`](yol-haritasi.md), kararların
> İngilizce özeti için [`call-pipeline/DECISIONS.md`](call-pipeline/DECISIONS.md).
>
> Not: Geliştirmede kullanılan ses kayıtları repoda yer almıyor. Günlükte geçen `rec_001` … `rec_021`
> o veri setindeki kayıtlardır.

---

## Sonuç

- Adım 0–10 tamamlandı, **88 test**.
- Temiz klonda `CHAOS=1` ile tam koşu: 20 kayıt `done`, `rec_020` nedeniyle `failed` (ses çok kısa),
  CRM'de 5 rezervasyon ve 9 şikâyet, **hiç duplicate yok**.
- Kararların özeti §8'de, tasarım üzerine soru-cevap §10–11'de.

**Her adımın sonundaki rutin:** testler yeşil → `git diff --staged` ile gizli bilgi kontrolü → `AI-Agents.md`
girdisi → (karar verildiyse) `DECISIONS.md` → notları güncelle → commit → push.
Push edilmiş geçmiş yeniden yazılmadı; hata olursa yeni commit atıldı.

---

## 1. Proje tek paragrafta

Bir şirketin çağrı merkezine gelen Türkçe telefon kayıtlarını alıyoruz. Her kaydı **yazıya döküyoruz** (STT),
içindeki **kişisel verileri maskeliyoruz**, çağrıda **toplantı talebi** ve/veya **şikâyet** var mı diye
çıkarıyoruz ve bunları **CRM'e** gönderiyoruz. Zor kısım işin kendisi değil, şu üç kural:

1. **Hiçbir kayıt kaybolmayacak.** Dış servisler (STT, CRM) bozulsa da, worker öldürülse de.
2. **Hiçbir şey iki kez oluşmayacak.** Retry'da, yeniden çalıştırmada, paralel worker'larda.
3. **Bir şirket (tenant) başka bir şirketin verisini asla göremeyecek.**

---

## 2. Bir kaydın hayatı (pipeline)

```
manifest.json
     │  (cli ingest)
     ▼
recordings tablosu: status=pending, step=transcribe
     │  (worker kuyruktan alır)
     ▼
transcribe ──► mask ──► extract ──► crm ──► done
  (STT API)   (PII'yi   (toplantı/   (POST /bookings,
               gizle)    şikâyet      POST /complaints)
                         çıkar)
```

- Her adım **sonucunu DB'ye yazar** ve `step` bir sonraki adıma geçer.
- Bir adım hata verirse önce **retry** yapılır. Hata sürerse `status=failed` olur. `step` hangi adımda
  kaldığını, `last_error` da nedenini gösterir.
- `cli reprocess`, failed kaydı **kaldığı adımdan** tekrar kuyruğa koyar. Önceki adımların sonuçları
  DB'de durduğu için onlar tekrar çalışmaz.

---

## 3. Anahtar kavramlar (sade dille)

### Multi-tenant ve RLS (Row Level Security)
- **Tenant** = sistemi kullanan bir şirket (`callpipeline`, seed'li ikinci kiracı `nova`; testler kendi `acme`sini açar).
- Her tabloda `tenant_id` kolonu var.
- **RLS**, Postgres'in kendi özelliğidir. Tabloya bir kural (policy) koyarsın: *"bu bağlantı sadece
  `tenant_id = app.tenant_id` olan satırları görebilir/yazabilir."*
- Önemli olan şu: uygulama kodu `WHERE tenant_id = ...` yazmayı **unutsa bile** DB başka tenant'ın
  satırını vermez. Filtre koda değil, veritabanına emanet.

### Fail-closed (kapalı varsayılan)
- Policy `current_setting('app.tenant_id', true)` ile karşılaştırma yapıyor. Tenant set edilmemişse
  bu değer NULL ya da `''` olur ve **hiçbir satırla eşleşmez**.
- Yani hata durumunda sonuç "**hiçbir şey görünmez**" olur, "her şey görünür" olmaz. Güvenli yöne düşüyor.

### SET LOCAL (neden SET değil?)
- Uygulama DB bağlantılarını bir **havuzda (pool)** tutar ve tekrar kullanır.
- Session seviyesinde `SET app.tenant_id = 'callpipeline'` dersen ayar o bağlantıda **kalır**. Havuz aynı
  bağlantıyı bir sonraki isteğe (belki `acme`ye) verir ve ayar oraya **sızar**.
- `SET LOCAL` (ya da `set_config(..., true)`) **sadece o transaction** boyunca geçerlidir.
  COMMIT/ROLLBACK olunca kendiliğinden sıfırlanır.

### İki DB rolü: callpipeline_owner ve callpipeline_app
- Docker'daki `POSTGRES_USER` (`callpipeline_owner`) **superuser**'dır. Superuser RLS'i **her zaman atlar**.
- Bu yüzden owner yalnızca şemayı kurar. Uygulama **`callpipeline_app`** ile bağlanır:
  `NOSUPERUSER NOBYPASSRLS`, yani RLS'e tabidir.
- `callpipeline_app`'in **DELETE yetkisi yok**. "Kayıt asla kaybolmasın" kuralı yetki seviyesinde de uygulanıyor.

### Kuyruk = Postgres tablosu
- Ayrı bir RabbitMQ/Redis yok. `recordings` tablosunun her satırı hem **veri** hem **iş**.
- Avantajı şu: durum değişikliği ve adım sonucu **aynı transaction'da** yazılır, arada kayıp olamaz.
- Worker işi şöyle alır (`claim_next_recording`, Adım 4):
  `SELECT ... FOR UPDATE SKIP LOCKED LIMIT 1`
  - `FOR UPDATE`: satırı kilitler.
  - `SKIP LOCKED`: başka worker'ın kilitlediği satırı **atlar**. Böylece iki worker aynı kaydı alamaz.

### Lease (kira süresi): worker ölürse ne olur?
- Worker işi alırken `locked_by = ben`, `locked_until = şimdi + 2 dk` yazar ve çalıştıkça süreyi uzatır.
- Worker öldürülürse süre dolar ve başka bir worker işi "süresi dolmuş" diye **tekrar alır**.
- Temiz kapanışta (`docker compose stop`, Ctrl+C) worker işi hemen geri verir (`PostponeAsync`), kira beklenmez.

### Idempotency-Key (duplicate'a karşı)
- CRM mock her POST'ta `Idempotency-Key` header'ı istiyor.
- **Aynı key + aynı body** tekrar gönderilirse mock yeni kayıt **oluşturmaz**, ilk cevabı tekrar
  döndürür (`Idempotent-Replayed: true`).
- **Aynı key + farklı body** gönderilirse → `422`.
- Key'i rastgele değil, **deterministik** üretiyoruz: `SHA-256(path + JSON gövde)` ilk 32 karakter.
  Aynı istek aynı key, başka slot başka key. Key tek başına yetmez, bkz. §4 kayıp cevap.

---

## 4. CRM mock'taki tuzaklar (kaynak kodu okuyarak bulduk)

| Durum | Ne oluyor? | Bizim için anlamı |
|---|---|---|
| `429` | Saniyede 2 isteği geçince. **Tüm worker'lar için ortak** limit | `Retry-After` kadar bekle, tekrar dene |
| `500` | %15 ihtimalle, **yazmadan önce** | Güvenli hata: hiçbir şey oluşmadı, tekrar dene |
| 8 sn gecikme | %10 ihtimalle | HTTP timeout'u ≥ 15 sn olmalı |
| **Kayıp cevap** | %5: kayıt **yazılır**, sonra bağlantı kesilir | **En tehlikelisi.** "Başarısız" sanıp başka slota geçersek **çift rezervasyon** olur |
| `409` de key'e kaydediliyor | Aynı key ile tekrar → hep 409 | Farklı slot = farklı body = **farklı key** gerekir |
| `GET /bookings`, `/complaints` | CHAOS'tan etkilenmiyor | Belirsiz durumda "gerçekten yazıldı mı?" diye bakılabilecek güvenilir kaynak |

**Kayıp cevap stratejisi:** Timeout ya da kopan bağlantı "başarısız" değil, "**belirsiz**" demektir.
Retry önce `GET /bookings` ile kendi `call_id`'sini arar, varsa sahiplenir. Sadece aynı key'e güvenmek
yetmez: retry takvimi yeniden okur, kendi slotunu dolu görür, başka slot seçer ve yeni key ile ikinci kayıt açar.

## 5. Veri setindeki tuzaklar

- **`rec_021` = `rec_001`**: Ses dosyası birebir aynı. Karar: ingest'te aynı kiracıda aynı SHA-256 varsa
  `done` + `duplicate_of`, işlenmez, CRM'e gitmez (DECISIONS: "The same audio twice is one call").
- **`rec_020` sadece 2 KB**: ~0,06 sn. ElevenLabs `400 audio_too_short` döner. Karar: nedeniyle `failed` kalır,
  reprocess çözmez; beklenen son durum 20 done + 1 failed.
- **Neden önemli:** İkisi de temel kuralları sınıyor: `rec_020` "kayıt sessizce atlanmaz", `rec_021` "hiçbir şey iki kez oluşmaz".
  Adım 0'da dosya boyutu ve hash'lere bakarak fark ettik.
- Takvim: hafta içi 10:00–17:00 saatlik slotlar. Bazı slotlar **çağrı saatinden önce**, onlar seçilemez.

---

## 6. Proje yapısı

```
CallPipeline.slnx
src/
  CallPipeline.Core/            domain: durumlar, slot seçimi, maskeleme (hiçbir şeye bağımlı değil)
  CallPipeline.Infrastructure/  Postgres (Npgsql + Dapper), STT ve CRM HTTP istemcileri
  CallPipeline.Worker/          kuyruktan iş alıp pipeline'ı çalıştırır (birden fazla çalışabilir)
  CallPipeline.Api/             tenant olarak: kayıtlar, transkript, toplantı/şikâyet listesi
  CallPipeline.Cli/             ingest, reprocess, status, api-key
tests/
  CallPipeline.Tests/           xUnit (+ gerçek Postgres ile testler)
db/init/                 Postgres ilk açılışta bu SQL'leri sırayla çalıştırır
docker-compose.yml       postgres + crm-mock + ingest + worker + api
```

**Bağımlılık tek yönlü:** `Worker / Api / Cli → Infrastructure → Core`.
`Core` hiçbir şeyi bilmediği için slot seçimi ve maskeleme **DB ya da HTTP olmadan** test edilir.

---

## 7. Adım günlüğü

### Adım 0: Keşif ✅
- README, `crm-mock/server.py`, manifest ve kayıtları okuduk. Bölüm 4 ve 5'teki bulgular buradan çıktı.

### Adım 1: İskelet ✅  (commit `5fc4b3c`)
- **Ne yaptık:** 6 projelik solution, proje referansları, Npgsql + Dapper paketleri,
  `docker-compose.yml` (postgres:17 + crm-mock), `.gitignore`'a `bin/ obj/` vb.
- **Neden Dapper, EF Core değil:** `SET LOCAL` ve `FOR UPDATE SKIP LOCKED` gibi SQL'leri **açıkça**
  görmek istiyoruz. EF bunları gizler, "SQL tam olarak ne?" sorusuna net cevap veremeyiz.
- **Compose detayları:**
  - `${POSTGRES_OWNER_PASSWORD:-owner_dev_pw}` → `.env` varsa oradan, yoksa dev varsayılanı.
    Böylece projeyi deneyen herkes tek komutla çalıştırabilir.
  - `./db/init` → `/docker-entrypoint-initdb.d`: SQL'ler **sadece volume boşken** çalışır.
  - `crmdata` volume: mock'un rezervasyonları restart'ta kaybolmaz. Sıfırlamak için `docker compose down -v`.
  - `healthcheck`: sonra worker'ı "DB hazır olunca başla" diye bağlayacağız.
- **Yaşanan iki sorun (AI-Agents.md için iyi örnek):**
  1. `dotnet sln add (Get-ChildItem ...)` **sessizce** başarısız oldu. PowerShell 5.1'de dosya nesnesi
     metne çevrilince tam yol değil, sadece dosya adı geliyor. `.slnx` boş kaldı.
     Build uyarısından ("Unable to find a project") fark ettik. Çözüm: `.FullName`.
  2. `obj/` klasörleri `.gitignore` güncellenmeden commit'lenmişti (içinde yerel bilgisayarın
     dosya yolları vardı). Push edilmeden önce `git reset --soft HEAD~2` + `git rm -r --cached` ile tek temiz commit'e indirdik.
  - **Ders:** "hata vermedi" ≠ "işini yaptı". Her adımda sonucu doğrula.

### Adım 2a: Roller + şema + RLS ✅  (commit `c5beb80`)
- **Dosyalar:** `db/init/01-roles.sql`, `02-schema.sql`, `03-rls.sql`; compose'a `CALLPIPELINE_APP_PASSWORD`.
- **Tablolar:**

  | Tablo | Ne tutar | Not |
  |---|---|---|
  | `tenants` | şirketler | `id` sadece `a-z0-9_-` (boş string tenant olamaz) |
  | `recordings` | her çağrı **+ kuyruk durumu** | `status`, `step`, `attempts`, `last_error`, `locked_by/until`, `next_attempt_at`, `audio_sha256` |
  | `transcripts` | ham ve maskeli metin | `raw_text` maskeleme bitince NULL'lanır |
  | `meetings` | ne istendi + ne rezerve edildi | `pending / booked / needs_follow_up` |
  | `complaints` | şikâyet özeti + CRM id | `pending / sent` |

- **Neden PK `(tenant_id, id)`:** `rec_001` başka şirkette de olabilir. Alt tablolar da
  `(tenant_id, recording_id)` ile FK veriyor. Bir transkript başka tenant'ın kaydına **bağlanamaz**.
- **Neden PK `(tenant_id, recording_id)` meetings/complaints'te:** bir çağrı = en fazla 1 toplantı
  ve 1 şikâyet. DB seviyesinde ilk duplicate savunması.
- **Neden `CHECK (... IN ...)`, ENUM değil:** enum'a değer eklemek/çıkarmak zahmetli, CHECK tek satırla değişir.
- **`USING` vs `WITH CHECK`:** `USING` = okurken neyi görürsün. `WITH CHECK` = yazarken neye izin var.
  İkisi birlikte, `callpipeline` olarak bağlanan birinin `acme` adına satır **eklemesini** de engelliyor.
- **`FORCE ROW LEVEL SECURITY`:** normalde tablo sahibi RLS'ten muaf. FORCE bunu kaldırır (ek katman).
- **`\getenv` ile şifre:** şifre SQL dosyasına gömülmüyor, env'den okunuyor. Env yoksa init **hata verip durur**.
- **Ham transkript politikası:** maskeleme başarılı olunca `raw_text` aynı transaction'da silinir.
  Başarısız olursa retry için ham metin hâlâ elimizde olur.
- **Doğrulama:** `docker compose down -v && up -d`, `callpipeline_app` ile psql'de 5 senaryo
  (set'siz yazma hatası, başka tenant'a yazma hatası, aynı id farklı tenant, set'siz okuma 0 satır, DELETE yasak).

### Adım 2b: Tenant izolasyon testleri (xUnit + Testcontainers) ✅  (commit `d9c70f8`)
- **`Database.InTenantAsync`** (`src/CallPipeline.Infrastructure/Database.cs`): tenant verisine erişmenin
  **tek kapısı**. Bağlantı aç → transaction → `set_config('app.tenant_id', @id, true)` → iş → commit.
  - `set_config(..., true)` = `SET LOCAL`. `SET LOCAL` parametre almadığı için fonksiyon hâli kullanılıyor
    (SQL injection yok).
  - İş exception fırlatırsa commit'e ulaşılmaz, `await using` transaction'ı dispose eder → **otomatik rollback**.
- **Testcontainers**: test başında Docker'da gerçek Postgres 17, **aynı `db/init` script'leri**.
  Testler **`callpipeline_app` ile** bağlanır (owner superuser olduğu için RLS'i atlar, testler yanlışlıkla geçerdi).
- Her test **rastgele tenant id** kullanıyor (`callpipeline_3fa2…`), çünkü container paylaşılıyor.
- **9 test:** kendi satırını görür · başka tenant'ı açıkça istese de göremez · başka tenant adına yazamaz ·
  güncelleyemez · tenant yoksa 0 satır · ayar havuzdaki bağlantıya sızmaz · DELETE yok ·
  rol RLS'i atlayamaz · **her tablo RLS + FORCE'lu** (yeni tablo RLS'siz eklenirse kırılır).
- **Sızıntı testi detayı:** Npgsql normalde havuza dönen bağlantıyı `DISCARD ALL` ile sıfırlar ve bu,
  hatayı gizlerdi. `NoResetOnClose = true` ile sıfırlamayı kapattık (PgBouncer transaction modu gibi).
- **Testin gerçekten yakaladığını kanıtladım:** `complaints` RLS bloğunu yorum satırı yaptım →
  `Every_table_has_row_level_security_forced` kırıldı ve `["complaints"]` dedi. Geri aldım.
- **Tuzak:** obsolete uyarısı "kayboldu" sandım ama dosya değişmediği için proje yeniden derlenmemişti.
  Uyarılar sadece derleme sırasında yazılır.

### Commit kimliği
- Commit'lerde author + committer **e-postası düz metin** saklanır (`.patch` URL'sinden görülebilir).
- Bu repo için `git config user.email` = GitHub **noreply** adresi. Push öncesi 3 commit
  `git rebase origin/main --exec "git commit --amend --no-edit --author=..."` ile düzeltildi
  (tarihler korundu).

### Adım 3: `ingest` ✅
- **Ne yapar:** `manifest.json` → her kayıt `recordings` tablosuna `status=pending, step=transcribe`.
  Kuyruğa girmek = bu satırın var olması.
- **Dosyalar:** `Infrastructure/CallPipelineDataSource.cs` (bağlantı `CALLPIPELINE_DB` env'den),
  `Infrastructure/Ingest/Manifest.cs`, `Infrastructure/Ingest/ManifestIngestor.cs`, `Cli/Program.cs`,
  `Tests/IngestTests.cs`.
- **Idempotent:** `ON CONFLICT (tenant_id, id) DO NOTHING`. Tekrar çalıştırmak kayıt çoğaltmaz,
  **işlenmiş kaydın durumunu sıfırlamaz** (sıfırlasaydı yeniden işlenir → CRM'de duplicate riski).
- **Tenant başına bir transaction**, her biri kendi RLS bağlamında (`InTenantAsync`).
- **Eksik ses dosyası sessizce atlanmaz:** `failed` + `step=transcribe` + `last_error` olarak **DB'ye yazılır**
  (README: "visible status… and why"), ayrıca listelenir, exit code 1. `audio_sha256` bu yüzden NULL olabilir.
  (İlk sürüm sadece konsola yazıyordu → README'yi tekrar okurken yakalandı, düzeltildi.)
  Manifest'te tanımsız tenant'a ait kayıt varsa hiçbir şey yazılmaz.
- **Manifest okuma katı:** `RespectNullableAnnotations` + `RespectRequiredConstructorParameters` →
  eksik/null alan okurken patlar, DB'de değil.
- **`RecordedAt.ToUniversalTime()`:** Npgsql `timestamptz`'ye sadece UTC `DateTimeOffset` yazar.
  `08:49:28+03:00` → `05:49:28Z` (aynı an).
- **SHA-256** ingest'te hesaplanır (stream ile) → `rec_001` ve `rec_021` aynı hash, doğrulandı.
- **`file_path` göreli** (`recordings/rec_001.wav`) → host'ta da container'da da çalışır.
- **CLI exit code'ları:** 0 başarılı · 1 eksik dosya · 2 yanlış kullanım.
- **Yaşanan sorun:** Windows'ta kurulu **Postgres 18 servisi 5432'yi tutuyordu**. `localhost:5432` →
  yanlış DB → "password authentication failed". `Get-NetTCPConnection -LocalPort 5432` ile bulundu.
  Çözüm: compose host portu `${POSTGRES_HOST_PORT:-5433}:5432`. Container içinde hâlâ 5432
  (worker/api Docker ağından `postgres:5432` ile bağlanacak).
- **Docker kuralı:** `docker-compose.yml` değişti → `docker compose up -d` (container yeniden oluşur).
  `db/init/*.sql` değişti → `docker compose down -v` + `up -d` (init sadece boş volume'da çalışır).
- **Lokal çalıştırma:**
  ```powershell
  $env:CALLPIPELINE_DB = "Host=localhost;Port=5433;Database=callpipeline;Username=callpipeline_app;Password=app_dev_pw"
  dotnet run --project src/CallPipeline.Cli -- ingest
  ```
> Kalan adımların içeriği `yol-haritasi.md` ile karşılaştırılarak tamamlandı (2 Kasım).
> Parantez içi: yol haritasındaki bölüm.

### Adım 4: Worker + kuyruk ✅  (21/21 test; YH §4 "kayıp yok", "retry")
- [x] **Claim** (`db/init/04-queue.sql`, `claim_next_recording`): `SECURITY DEFINER` fonksiyon =
  tenant'lar arası **tek** istisna. Sadece `(tenant_id, id, step, attempts)` döner, veri döndürmez.
  `FOR UPDATE SKIP LOCKED` → iki worker aynı kaydı alamaz. Alır: `pending` + vakti gelmiş, ya da
  `processing` + **kirası dolmuş** (ölen worker). `SET search_path = public` + `REVOKE FROM PUBLIC`.
- [x] **Lease + heartbeat** (`JobRunner`): kira 2 dk, her ~40 sn uzatılır. Worker ölürse heartbeat durur,
  2 dk sonra başkası alır.
- [x] **Sahiplik kontrolü:** her UPDATE `WHERE locked_by = @workerId`. Kirası elinden alınmış worker'ın
  geç gelen sonucu **reddedilir** (çift işlemeye karşı ikinci kilit).
- [x] **Dış iş transaction dışında**, sonuç + adım geçişi **tek transaction'da** (`SaveResult` delegesi).
  Önce UPDATE (sahiplik + kilit), sonra save; save patlarsa adım geçişi de geri alınır.
- [x] **Retry:** üstel bekleme + jitter (yarısı sabit, yarısı rastgele), 5 deneme → `failed`
  (`step` + `last_error`). `PermanentStepException` → hemen `failed`. `attempts` her adımda sıfırlanır.
- [x] Worker kapanırken (Ctrl+C) iş failed sayılmaz. 4 Kasım'dan beri iş hemen `pending`e döner; çökmede kira dolunca devralınır.
- [x] Loglarda sadece tenant/kayıt/adım/hata; transkript içeriği yok.
- [x] Şimdilik her adım `NotImplementedStep` → gerçek worker 21 kaydı `failed: not implemented` yaptı,
  hiçbiri atlanmadı.
- **Testler:** `QueueTests` (20 eşzamanlı claim → 20 farklı kayıt · kira dolunca devralma ·
  done/failed/vakti gelmemiş alınmaz · tenant'lar arası claim doğru tenant'ı döner) +
  `JobRunnerTests` (sona kadar işler · retry sonrası devam · tükenince failed · permanent hemen failed ·
  devralma sonrası geç sonuç atılır). Bu testler **kendi container'ını** kullanır (claim tüm tenant'lara bakar).
- **AI hatası:** `IReadOnlyList.IndexOf` yok (CS1929) → gizli dizi + `Array.IndexOf`.
- **Açık kalanlar:**
  - `step_log` yapılmadı (YH'de opsiyonel; `last_error` "neden"i veriyor; sorulursa: sadece son hata tutuluyor)
  - [x] 2–3 worker ile gerçek deneme (Adım 9, Adım 10)
  - [x] DECISIONS: retry/backoff + claim fonksiyonu kararı
  - [x] AI-Agents "Queue and worker" girdisi

### Adım 5: STT entegrasyonu ✅  (31 test; YH §1)
- [x] **Karar (3 Kasım): ElevenLabs Scribe**, olmazsa Groq Whisper. Neden: `.env.example`'da
  `ELEVENLABS_API_KEY` var → beklenen anahtar, README'ye ek kurulum yazmaya gerek yok.
  DECISIONS'ta alternatifleriyle (Groq, faster-whisper yerel) yazılı.
- [x] ⚠ **Adım 7 için ayrıca bir LLM anahtarı gerekecek** (ElevenLabs sadece STT). YH §1: Groq LLM, ücretsiz.
  → README'de 2 anahtar olacak; ya da extraction'ı da tek sağlayıcıya toplama kararı (Adım 7'de).
- [x] `ISpeechToText` (arayüz, genel) + `ElevenLabsTranscriber` (uygulama, sağlayıcı adlı) + `TranscribeStep`
  → `transcripts.raw_text` (save callback'te, `ON CONFLICT DO UPDATE`), `audio_sha256` her seferinde yazılır
- [x] Hata sınıfları: dosya yok / 400 / 422 → kalıcı · 401, 429, 5xx, timeout, anahtar yok → retry → failed
- [x] **`reprocess <tenant> [recording]`** öne çekildi (gerçek ihtiyaç doğdu) + test: transcribe tekrar çağrılmıyor
- [x] **Gerçek çalıştırma (3 Kasım):** 20/21 transcribe done. **`rec_020` → ElevenLabs `400 audio_too_short`
  → kalıcı, `failed` + neden.** Karar: "boş = done" değil, görünür failed (README: "done, or failed with a reason").
- [x] "started" logu eklendi (uzun STT çağrısı "takıldı" gibi görünüyordu)
- **Yaşanan sorunlar (AI-Agents'a):**
  1. Anahtar `.env.example`'a yazıldı (commit'lenmeden yakalandı) → `.env`'e taşındı.
  2. Tek seferlik taşıma komutu tekrar çalıştırılınca `.env`'deki anahtar **boşaldı** → yeni anahtar.
  3. Worker `dotnet run` ile `src/CallPipeline.Worker` klasöründe çalışıyor → varsayılan ses kökü yanlış →
     21 kayıt `audio file not found` ile failed (kayıp yok) → `CALLPIPELINE_AUDIO_ROOT` zorunlu hâle geldi.
  4. PS 5.1 `Get-Content` BOM'suz UTF-8'i ANSI okuyor → `Masaüstü` → `MasaÃ¼stÃ¼` → **`-Encoding UTF8`**.
  5. Worker'lar STT ortasında durduruldu → kira doldu → yeni worker devraldı (canlı "worker öldürme" kanıtı).
- **Lokal env yükleme (her yeni terminalde):**
  ```powershell
  Get-Content .env -Encoding UTF8 | Where-Object { $_ -match '^\s*[^#].*=' } | ForEach-Object { $n, $v = $_ -split '=', 2; Set-Item "env:$($n.Trim())" $v.Trim() }
  ```

### Adım 6: PII maskeleme ✅  (47 test; YH §4 "kişisel veri maskeleme")
- **Veriye bakıldı (3 Kasım):** e-postalar düz yazılmış (`kerem@example.com`), isimler bol ("Kerem Bey",
  "Ben Ece", "Mert Can Yılmaz", `Kerem'e`). **Telefon/TCKN/kart/IBAN veri setinde yok** → unit testle kanıtlanacak.
- **Tasarım:** sayısal PII sadece doğrulamadan geçerse (TCKN checksum, Luhn, IBAN mod-97) → tarih/saat/sipariş no
  okunur kalır. İsimler **LLM'siz**: Türkçe isim listesi (+0–2 soyad) + "X Bey/Hanım" kalıbı. Neden: ham PII'yi
  ikinci bir dış servise göndermemek, deterministik test, ek anahtar yok. Bedel: listede olmayan + unvansız isim kaçar.
  Liste bilerek "Deniz, Umut, Yıldız" gibi sıradan kelime olan isimleri içermiyor ("Yıldız Yazılım" maskelenmesin).
- **`pii_counts jsonb`**: ne maskelendiği sayılır (`{"NAME":3,"EMAIL":2}`), değerler saklanmaz.
  Yerelde `ALTER TABLE` ile eklendi (down -v → 20 transkript için ElevenLabs kotası yeniden harcanırdı).
- **Test verisi notları:** TCKN örneği `10000000146` = Atatürk'ün bilinen TC no'su (kamuya açık, checksum'ı geçen
  klasik örnek; bilinçli bırakıldı). "Sayın Ata Bey" testi: listede olmayan, sadece unvanla yakalanan isim örneği;
  veri setinde yok, AI seçti.
- [x] Regex + doğrulama: telefon, e-posta, TCKN (checksum), kart (Luhn), IBAN (TR + 24 hane)
- [x] İsimler: isim listesi + unvan kuralı (LLM yok); sınırlar DECISIONS'a yazıldı
- [x] Etiketler İngilizce (repo dili): `[NAME]`, `[EMAIL]`, `[PHONE]`, `[ID_NUMBER]`, `[CARD]`, `[IBAN]`
- [x] Loglara ham transkript / PII yazılmıyor (log sadece "mask started/done")
- [x] Unit testler Core'da, DB'siz (`PiiMaskerTests`)
- **AI hatası (testler yakaladı):** ilk isim regex'i "Ben Ece"yi tek eşleşme alıp sadece ilk kelimeye ("Ben")
  bakıyordu → Ece/Kerem kaçtı. Düzeltme: önce tek kelime listede mi, sonra soyad uzatması (`SurnameRegex`).
  Ders: testler AI'ın hatasını yakaladı.
- **Gerçek veri kontrolü:** maskeli metinlerde kalan tüm büyük harfli kelimeler sayıldı (psql `regexp_matches`).
  Şüpheli tek kelime `Yılmaz` → hep şirket adı (Yılmaz Lojistik/Oto/Otomotiv). Şirket adının STT tarafından bozulmuş yazımları da isim sanılmamalı.
  Sınır: soyaddan türeyen şirket adları maskelenmez (DECISIONS'ta).
- Reprocess → `rec_020` yine transcribe'da düştü (1 ElevenLabs çağrısı harcar, bilinçli kabul).
  Extract "not implemented" ile failed → Adım 7 bitince `reprocess callpipeline` extract'tan devam ettirir.

### Adım 7: Toplantı/şikâyet çıkarımı + slot seçimi ✅ (7a + 7b, 76 test)  (YH §1, §4 "doğru slot")
**7a – Çıkarım (63 test, 3 Kasım):**
- [x] Groq `openai/gpt-oss-120b` (`GROQ_MODEL` ile değişir), `temperature 0`, `json_object`; girdi = **maskeli** metin + çağrı zamanı (İstanbul + gün adı)
- [x] LLM sadece *ne istendi*: alıntı + yerel start/end + İngilizce şikâyet özeti. Saati **kod** çözer: `RequestedTime`
  (parse edilemeyen / çağrıdan önce / bitiş<başlangıç → saat düşer → `needs_follow_up`). Npgsql timestamptz'e sadece UTC yazar → `ToUniversalTime`.
- [x] `extractions` tablosu YOK: sonuç direkt `meetings`/`complaints` (`pending`). Upsert `WHERE status='pending'` → CRM'e gitmiş satır ezilmez.
- [x] Hata sınıfları STT ile aynı (400 kalıcı; 401/5xx/bozuk JSON retry).
- **Gerçek koşuda bulunan sorun:** Groq ücretsiz TPM 8000 → 429'lar deneme hakkı yiyordu. Çözüm: `RateLimitedException` +
  `Retry-After` kadar bekle, `PostponeAsync` ile `attempts - 1` (hak yemez). Logda "attempt 3" sabit kalıyor = kanıt.
  Bedel: günlük kota biterse kayıt `pending` bekler (failed olmaz), `last_error`'da 429 görünür. Adım 8'de CRM 429'u için de kullanılacak.
- **Benim hatam:** GroqCallAnalyzer + ICallAnalyzer'ı `CallPipeline.Core`'a koymuştum (namespace Infrastructure olduğu için derlendi) → Infrastructure'a taşındı. Core = saf mantık, HTTP yok.
- **Sonuç (elle transkriptle kontrol, o koşuda 20/20; sonraki koşuda sabit olmadığı görüldü, bkz. Adım 10):** 9 toplantı (013, 015 saatsiz; 010 "bugün 10" ama çağrı 11:31 → düştü,
  müşteri zaten "kesin değil" diyor), 10 şikâyet; 011 (yarıda kesik) ve 017 (toplantı reddi) boş = doğru.
- Çağrıların hepsi **Cuma 30 Ekim**; slotlar hafta içi 10–17 saatlik, 30 Eki–13 Kas.
**7b – Slot seçimi ✅ (76 test):**
- [x] `SlotSelector.Choose(request, freeSlots, callTime)` Core'da, I/O yok. Saat yok → null (follow-up); aralık → içine
  **tam sığan** en erken boş slot, yoksa follow-up (müşterinin koşulu); tam saat → `Start >= istenen` olan ilk boş slot
  (boşsa kendisi, değilse sonraki — tek koşul); çağrıdan önce başlayan slot asla.
- [x] 15:30 → 16:00 (15:00 müşteriden önce başlıyor). Cmt 16:00 / Cuma 18:00 → Pzt 10:00.
- [x] 13 test, gerçek çağrılardan + mock takviminden. 409 → slotu listeden çıkar, tekrar Choose (Adım 8).
- Sınır: "sonraki en erken" için üst sınır yok (mock takvimi 2 hafta); gerçekte 1 hafta cap + follow-up.

### Adım 8: CRM istemcisi ✅ (83 test)  (YH §4 "duplicate olmasın")
- **Durum (3 Kasım akşam):** ✅ uygulandı, 82 test. CHAOS=1 gerçek koşu: 20/20 done, 5 booking + 10 complaint, **duplicate yok**
  (call_id ve slot tekrarı yok). 429/500'ler atlatıldı. Slotlar takvimle elle doğrulandı: rec_016 13:00 baştan dolu → 14:00;
  rec_014 → Pzt 10; rec_002 → Pzt 11; rec_004/005 → Pzt 14/15 (Pzt 12,13 baştan dolu); rec_012 aralığı (12–13) dolu → follow-up.
  Dürüst not: bu koşuda "kayıp cevap" tetiklenmedi (%5 × 15 yazma) → CrmStepTests kanıtlıyor.
- İlk çalıştırmada worker açılmadı: placeholder foreach kalmıştı → `crm` için 2 handler → JobRunner başlangıçta reddetti (iyi davranış).
  Dosyalar: `Crm/CrmClient.cs`, `Steps/CrmStep.cs`, `CrmStepTests.cs` (6 test → 82), Program.cs (CrmClient + CrmStep; placeholder foreach + `NotImplementedStep.cs` Adım 10'da silindi).
- **Mock bulguları (server.py):** 409 da idempotency key altında saklanıyor → başka slot = başka key şart. Slot string'i birebir
  karşılaştırılıyor ("2026-11-03T15:00:00+03:00"). Kayıp cevap sadece 201'de, yazma commit'lendikten sonra. GET /bookings, /complaints chaos'suz.
- **Tasarım:** `call_id = "tenant/rec"` (CRM ortak, id'ler kiracılar arası çakışır). Idempotency key = SHA-256(path+JSON) → aynı istek replay,
  farklı istek yeni key. **Asıl tuzak:** kayıp cevap → retry'da bizim slot dolu görünür → başka slot seçilir → duplicate. Çözüm:
  önce GET /bookings ile `call_id` ara, varsa sahiplen (reconciliation). Sonra SlotSelector → POST; 409 → slotu listeden çıkar, tekrar seç;
  slot kalmazsa needs_follow_up. 429 → RateLimitedException (hak yemez), 500/timeout/kopma → retry, 422 → kalıcı.
- **8b:** rec_021 = rec_001 aynı ses → ingest'te aynı kiracıda aynı SHA-256 varsa `status=done, step=done, duplicate_of=rec_001`,
  işlenmez (STT/LLM/CRM yok), CLI "DUPLICATE AUDIO" yazar. Kiracılar arası duplicate sayılmaz (bilerek). Sınır: sadece birebir kopya.
  Yerelde `ALTER TABLE recordings ADD COLUMN duplicate_of text`. Hedef 83 test. Commit: "feat: CRM integration and duplicate audio detection".
- **Final temiz koşu uyarısı:** down -v + CRM state silinince 20 kayıt yeniden STT (~55 dk ElevenLabs) → önce kalan krediye bak.
- [x] CRM'den **önce** niyeti DB'ye yaz; dönen id'yi kaydet; id varsa tekrar gönderme
- [x] Deterministik `Idempotency-Key` (slot dahil; 409 da key'e kaydediliyor)
- [x] 409 → sonraki slot (yeni key) · timeout/kopuk bağlantı = **belirsiz** → aynı key ile tekrar · `GET /bookings` ile mutabakat
- [x] 429 + `Retry-After` (limit tüm worker'larda ortak), HTTP timeout ≥ 15 sn
- [x] `rec_021` kopyası kararı
- [x] Kalan risk DECISIONS'ta açıkça yazıldı

### Adım 9: API + CLI + ikinci tenant + compose ✅  (3 Kasım akşam, 87 test)
- **8 commit'i:** "CRM integration and duplicate audio detection" (CLI'daki DUPLICATE AUDIO satırı o commit'te eksikti → 9a'da girdi).
- **9a API:** `X-Api-Key` → SHA-256 hash (`tenants.api_key_hash`; 256 bit rastgele → bcrypt gereksiz). Kiracı bilinmeden RLS her şeyi
  gizler → dar `SECURITY DEFINER` `tenant_for_api_key` (05-api.sql). Endpoint sorgularında **WHERE tenant yok, bilerek** → RLS.
  Başka kiracının kaydı = 404 (yok ile aynı). Endpoint: /recordings, /recordings/{id}/transcript, /meetings, /complaints, /health.
  Anahtar: `callpipeline api-key <tenant>` (bir kez basılır, sadece hash saklanır, yenisi eskisini geçersiz kılar). CLI `status <tenant>`.
- **İkinci kiracı `nova`** (06-seed-nova.sql): 2 done kayıt, maskeli transkript, 1 follow-up. `acme` değil çünkü testler `acme`yi kendisi açıyor.
  Id'ler (rec_001) callpipeline ile bilerek çakışıyor. Elle doğrulandı: aynı rec_001 → farklı veri; nova→callpipeline rec_005 = 404; anahtarsız = 401.
- `ApiTests` (WebApplicationFactory + Testcontainers): kendi verisi, başka kiracı 404, anahtarsız/yanlış 401.
- PS 5.1 pipe ASCII'ye çevirir → seed'i psql'e verirken `$OutputEncoding = UTF8`.
- **9b compose:** tek Dockerfile (worker+api+cli tek imaj, `USER $APP_UID` root değil), `.dockerignore` (.env imaja giremez),
  servisler ingest (çalışıp çıkar) / worker (`--scale worker=3`) / api (:8000). Ses + manifest read-only mount. Worker ingest'i beklemez
  (kuyruğu yoklar; eksik dosyada ingest exit 1 olsa da işlem sürer). Anahtarlar tek tek, `env_file` yok (yerel CALLPIPELINE_DB=localhost sızmasın).
  `GROQ_MODEL:-default` (boş değer de default'a düşer).
- **Bulunan:** Npgsql Linux'ta Kerberos kütüphanesini yüklüyor → her container'da `libgssapi_krb5.so.2` hatası (ölümcül değil) → imaja `libgssapi-krb5-2`.
- API saatleri UTC (`Z`), README'de yazıyor.

### Adım 10: Dokümanlar + son kontrol ✅  (4 Kasım, 88 test)
- [x] Temiz kapanışta iş hemen geri veriliyor (`JobRunner`, `PostponeAsync` + `CancellationToken.None`, `A_clean_stop_hands_the_job_back_at_once`). Çökme yolu değişmedi.
- [x] Sonar temizliği: placeholder foreach + NotImplementedStep.cs silindi; CLI DUPLICATE satırı return'den sonra kalmıştı (CS0162, hiç yazmıyordu) → düzeltildi; ingest "already known" = Total - Added (eksik dosya çift çıkarılıyordu). Sonar: 37 uyarı, 8'i düzeltildi, 29'u bilerek bırakıldı (hiçbiri bug değil). S1144 tuzak: CrmWork `init` setter'larını Dapper kullanıyor, silinmez.
- Boş catch sorusu: iptal normal akış; ayrı yakalanmazsa genel catch onu hata diye loglar.
- Canlı deneme (4 Kas): worker kill OK; rec_002/005/006/012 lease dolunca "attempt 2" ile devralındı, CRM'de duplicate yok. Bozuk anahtarda `failed` aşaması görülmedi (anahtar erken düzeltildi, retry kendiliğinden toparladı) → rec_020 ile ayrıca denendi (aşağıda).
- Prompt testi (rec_004 + rec_019, 5'er kez): iki satırla rec_019 5/5, rec_004 3/5; "start must be set" cümlesiyle ikisi de 5/5. Diğer kayıtlar final koşuda görülecek.
- LLM aynı transkriptte koşudan koşuya değişiyor (temperature 0 olsa da): rec_004 "yarın ... 18:00" bu koşuda saatsiz → follow-up (önceki koşuda Pzt slotu); rec_019 "beni arasınlar" bu koşuda meeting sayıldı. "20/20" sabit değil; prompt düzeltildi, sınır DECISIONS "Not done"da. Slotlar işlenme sırasına da bağlı. Testi AI çalıştırdı (scratch kopya, `.env`'deki Groq anahtarıyla).
- rec_020: ElevenLabs 400 audio_too_short → kalıcı failed, beklenen sonuç (20 done + 1 failed). README ve DECISIONS'ta yazıyor.
- [x] Swagger eklendi (Swashbuckle 10.3.1, `/swagger`, Authorize = `X-Api-Key`, her ortamda açık; gerekçe DECISIONS'ta). Elle denendi: 200, yanlış id 404.
- [x] Canlı denemeler (bozuk anahtarda rec_020: 5 deneme, 401, failed; düzeltilince reprocess kaldığı adımdan devam etti): çalışırken worker öldür; STT anahtarını boz → failed → düzelt → reprocess. Sonuçları README'ye.
- [x] (4 Kas, temiz klonda: 20 done + rec_020 failed, 5 booking, 9 complaint, duplicate yok) Final temiz koşu: ElevenLabs kredisine bak → `down -v` + CRM state sil → CHAOS=1 tam koşu → duplicate kontrolü
- [x] README: komutlar, worker sayısını artırma, örnek çıktı
- [x] DECISIONS + AI-Agents son hâli, "Not done" bölümü
- [x] **Temiz bir klonla** baştan çalıştırma testi
- Temiz klon DB kontrolü (4 Kas): 9 toplantı; 5 booked (016 Cuma 14, 002 Pzt 10, 004 Pzt 11, 005 Pzt 14, 014 Pzt 15), 4 follow-up (010, 012, 013, 015). rec_013 ve rec_015 transkriptinde müşteri hiç gün/saat söylemiyor, çağrı soruda bitiyor → follow-up savunulabilir.
- Sınır: "hata follow-up'a düşer" sadece modelin saati kaçırdığı durum için doğru. Model yanlış ama olası bir saat verirse yanlış slot alınır.
- rec_020 klonda doğrulandı (4 Kas): reprocess → "Queued again", sonra transcribe, attempts 1, 400 audio_too_short. Failed kayıt kaldığı adımdan devam ediyor.

---

## 8. Kararlar (hepsi DECISIONS.md'de)

| Karar | Seçim | Alternatif | Neden |
|---|---|---|---|
| Runtime | .NET 10 | .NET 8 | Makinede kurulu, LTS |
| DB | PostgreSQL 17 | — | RLS desteği; 18'de volume yolu değişti |
| DB erişimi | Dapper | EF Core | SQL açık ve görünür (`SET LOCAL`, `SKIP LOCKED`) |
| Kuyruk | Postgres tablosu | RabbitMQ / Redis | Ek servis yok; durum + iş tek transaction'da |
| Tenant izolasyonu | RLS + ayrı `callpipeline_app` rolü | Sadece `WHERE` filtreleri | Kod unutsa da DB korur; fail-closed |
| Durum alanları | `text + CHECK` | Postgres ENUM | Değiştirmesi kolay |
| Ham transkript | Maskeleme sonrası silinir | Şifreli saklama | Daha az PII = daha az risk |
| Silme | `callpipeline_app`'te DELETE yok | — | Kayıt kaybı yetki seviyesinde engelli |
| Compose şifreleri | `.env` yoksa dev varsayılanı | Zorunlu `.env` | Temiz makinede tek komut; sadece yerel |
| Postgres host portu | 5433 | 5432 | Yerel kurulu Postgres 5432'yi tutabiliyor (bende oldu) |
| Ingest tekrarı | `ON CONFLICT DO NOTHING` | Upsert / reset | İşlenmiş kaydı sıfırlamak duplicate riski |
| Eksik ses dosyası | `failed` satır + exit 1 | Sadece raporla / tüm ingest'i durdur | Kayıt görünür kalır, reprocess edilebilir ✔ DECISIONS'ta |
| Tenant'lar arası iş alma | `SECURITY DEFINER` claim fonksiyonu (sadece id döner) | Worker'a BYPASSRLS rolü | İstisna tek ve dar; veri yine RLS'ten geçer |
| Retry | 5 deneme, üstel + jitter; kalıcı hata hemen failed | Sabit bekleme / sonsuz retry | Geçici hatayı atlatır, sonsuza dönmez |
| Kirası dolan worker'ın sonucu | Reddedilir (`locked_by` kontrolü) | Kabul et | Devralan worker ile çift yazma olmaz |
| STT | ElevenLabs Scribe (yedek: Groq) | Groq / yerel faster-whisper | Anahtarı `.env.example`'da hazır; hızlı, Türkçe iyi |
| rec_021 kopyası | Aynı SHA-256 → done + duplicate_of, işlenmez | Ayrı çağrı saymak | Aynı ses = aynı çağrı; CRM'e iki kez gitmez |
| Swagger | Her ortamda açık | Sadece Development | Compose `Production` çalışıyor; veri yine anahtar ister |

---

## 9. AI kullanımı: ek notlar

> AI kullanımının tam kaydı `call-pipeline/AI-Agents.md`'de. Aşağıdakiler ilk adımlardan kısa örnekler.

- Adım 0: Mock kaynağını AI ile birlikte okudum. Kayıp cevap → çift rezervasyon riskini ve
  "409 da key'e kaydediliyor" detayını kaynak koddan doğruladım.
- Adım 1: AI'nın verdiği `dotnet sln add (Get-ChildItem ...)` komutu PS 5.1'de sessizce başarısız oldu.
  Build uyarısından fark ettim, `.FullName` ile düzelttim.
- Adım 1: `obj/` yanlışlıkla commit'lendi, push etmeden temizledim.

---

## 10. Tasarım üzerine sorular

Her soru, cevabın ayrıntılı anlatıldığı bölümü gösteriyor. Kısa cevaplar §11'de.

1. Uygulama neden `callpipeline_owner` ile bağlanmıyor? → §3 İki DB rolü
2. Geliştirici `SET app.tenant_id` yapmayı unutursa ne olur? → §3 Fail-closed
3. Neden `SET` değil de `SET LOCAL`? → §3 SET LOCAL
4. Neden PK sadece `id` değil de `(tenant_id, id)`? → §7 Adım 2a
5. `USING` ile `WITH CHECK` farkı ne? → §7 Adım 2a
6. `db/init` içindeki SQL'i değiştirdim, neden etkisi yok? → volume doluyken çalışmaz; `docker compose down -v`
7. CRM'e POST attık, bağlantı koptu. Başka slota geçmek neden tehlikeli? → §4 Kayıp cevap
8. 409 aldıktan sonra aynı key ile başka slot denersek ne olur? → §4 (422; farklı slot = farklı key)
9. Neden Postgres kuyruğu, neden RabbitMQ değil? → §8
10. İki worker aynı kaydı nasıl almıyor? Worker ölürse ne oluyor? → §3 Kuyruk, Lease
11. `rec_021` ile ne yaptın, neden? → §5
12. `ingest`'i iki kez çalıştırırsam ne olur? Neden durum sıfırlanmıyor? → §7 Adım 3
13. Manifest'te `+03:00` var, DB'ye neden UTC yazıyorsun? → §7 Adım 3
14. Testlerin RLS hatasını gerçekten yakaladığını nereden biliyorsun? → §7 Adım 2b (complaints deneyi)
15. Worker hangi tenant'ın işi olduğunu bilmeden RLS'li tabloyu nasıl okuyor? → §7 Adım 4 (claim fonksiyonu)
16. `SECURITY DEFINER` fonksiyon neden tehlikeli olabilir, nasıl korudun? → `search_path`, `REVOKE FROM PUBLIC`, sadece id döner
17. Worker STT'yi beklerken kirası dolarsa ne olur? → heartbeat; yine de dolarsa geç sonuç reddedilir
18. Neden HTTP çağrısını transaction içinde yapmıyorsun? → uzun açık transaction = kilit + bağlantı tutar
19. Jitter neden var? → aynı anda düşen worker'lar aynı anda tekrar denemesin (CRM rate limit)
20. Boş catch blokları neden var? → §7 Adım 10 (iptal normal akış)
21. Sonar'ın S1144 önerisini neden uygulamadın? → `init` setter'ları Dapper kullanıyor, silinirse eşleme bozulur
22. `temperature 0` neden aynı cevabı garanti etmiyor, nasıl sınırladın? → §7 Adım 10; saat kaçarsa follow-up olur; yanlış ama olası bir saat yine rezerve edilir (Not done'da yazılı).
23. Saat söylemeyen çağrıda (`rec_013`, `rec_015`) neden rezervasyon yok? → follow-up kararı; gereksinim satırıyla savun
24. Image ile container farkı, volume, `down -v`, `--scale`, tek image üç rol? → §7 Adım 9
25. Temiz kapanış ile `docker kill` farkı? → §3 Lease
26. `rec_020` neden `failed` kalıyor, neden `done` değil? → §5

---

## 11. Cevaplar

1. **Neden `callpipeline_owner` ile bağlanmıyor?** `callpipeline_owner` superuser, superuser RLS'i her zaman atlar. Onunla bağlansak kiracı izolasyonu çalışmazdı. Owner sadece şemayı kurar; uygulama `NOSUPERUSER NOBYPASSRLS` olan `callpipeline_app` ile bağlanır. Bu rolün DELETE yetkisi de yok.
2. **`app.tenant_id` set edilmezse?** Fail-closed: policy hiçbir satırla eşleşmez. Okuma 0 satır döner, yazma hata verir. Unutmak veri sızdırmaz, sadece "veri yok" gibi görünür. Ayrıca kod `Database.InTenantAsync` dışından tenant verisine gitmiyor.
3. **Neden `SET LOCAL`?** Bağlantılar havuzda tekrar kullanılıyor. Normal `SET` bağlantıda kalır ve bir sonraki kiracının isteğine sızabilir. `SET LOCAL` yalnızca o transaction'da geçerli. Biz parametre verebilmek için aynı işi yapan `set_config(..., true)` kullanıyoruz.
4. **Neden PK `(tenant_id, id)`?** `rec_001` iki kiracıda da olabilir, `nova` ile `callpipeline` bunu gösteriyor. Alt tablolar da `(tenant_id, recording_id)` ile FK veriyor, böylece bir transkript başka kiracının kaydına bağlanamaz.
5. **`USING` ve `WITH CHECK` farkı?** `USING` hangi satırları görebileceğini ve değiştirebileceğini belirler. `WITH CHECK` yazılan satırın kurala uymasını zorunlu kılar. İkisi birlikte başka kiracı adına satır eklemeyi de engeller.
6. **`db/init` değişti, neden etkisi yok?** Postgres bu dosyaları sadece volume boşken çalıştırır. Veri duruyorsa atlanır. `docker compose down -v` ile sıfırlamak gerekir; bu veriyi de siler.
7. **Bağlantı koptu, başka slota geçmek neden tehlikeli?** Kopma "başarısız" değil "belirsiz" demektir: CRM kaydı yazmış, cevap kaybolmuş olabilir. Başka slota geçersek aynı çağrı için ikinci rezervasyon oluşur. Bu yüzden her denemede önce `GET /bookings` ile `call_id` arıyoruz; kayıt varsa onu sahipleniyoruz.
8. **409'dan sonra aynı key ile başka slot?** Mock 422 döner, çünkü aynı key farklı gövdeyle gelmiş olur. 409 da key altında saklanıyor. Bizim key `SHA-256(path + JSON)` olduğu için farklı slot otomatik olarak farklı key üretiyor.
9. **Neden Postgres kuyruğu?** Ek servis yok ve durum ile adım sonucu aynı transaction'da yazılıyor; kuyruk ile veritabanı birbirinden kopamıyor. Bu ölçekte yeterli. Bedeli: çok yüksek hacimde broker kadar iyi ölçeklenmez.
10. **İki worker aynı kaydı nasıl almıyor, worker ölürse?** `FOR UPDATE SKIP LOCKED` kilitli satırı atlıyor. Worker 2 dakikalık lease alıp çalışırken uzatıyor. Ölürse uzatma durur, süre dolunca başka worker kaydı devralır. Bunu canlı denedik: `docker kill` sonrası kayıtlar `attempt 2` ile devam etti.
11. **`rec_021`?** SHA-256'sı `rec_001` ile aynı. Manifest'te saat farklı, yani "iki ayrı çağrı" da denebilir; ama iki gerçek çağrının bayt bayt aynı ses dosyası üretmesi neredeyse imkânsız, bu yüzden kopya saydık. Aynı kiracıda aynı ses aynı çağrıdır dedik: ingest'te `done` ve `duplicate_of` yazılıyor, STT/LLM/CRM'e gitmiyor. Kayıt görünür kalıyor. Sınırı: sadece birebir kopyayı yakalar, kiracılar arasında bakmaz.
12. **`ingest` iki kez çalışırsa?** `ON CONFLICT DO NOTHING` sayesinde kayıt çoğalmaz. Durumu sıfırlamıyoruz, çünkü sıfırlamak bitmiş kaydı yeniden işletir ve CRM'de duplicate riski doğurur.
13. **Neden UTC?** `timestamptz` bir anı saklar, `+03:00` ile `Z` aynı andır. Npgsql de bu kolona sadece UTC kabul ediyor. Göreli zamanlar yine İstanbul'a göre çözülüyor, API ise UTC dönüyor.
14. **Testler RLS hatasını yakalıyor mu?** Denedim: `complaints` RLS bloğunu kapattım, `Every_table_has_row_level_security_forced` kırıldı ve `["complaints"]` dedi. Sonra geri aldım. Testler de superuser değil `callpipeline_app` ile çalışıyor, yoksa yanlışlıkla geçerdi.
15. **Worker kiracıyı bilmeden nasıl okuyor?** `claim_next_recording` adlı dar bir `SECURITY DEFINER` fonksiyonu kullanıyor. Fonksiyon sadece `tenant_id, id, step, attempts` döner. Asıl veriye worker sonra `InTenantAsync` ile, RLS altında gidiyor.
16. **`SECURITY DEFINER` neden tehlikeli?** Sahibinin yetkisiyle çalışır, yani RLS'i aşar. Yanlış yazılırsa veri sızdırır, `search_path` ile de kandırılabilir. Korumalar: sabit `search_path`, `REVOKE FROM PUBLIC`, sadece gerekli role izin ve veri değil yalnızca kimlik dönmesi.
17. **STT uzun sürerse kira dolar mı?** Heartbeat yaklaşık 40 saniyede bir uzatıyor. Yine de elden giderse adım iptal ediliyor. Geç gelen sonuç da `locked_by` kontrolünde reddediliyor, yani iki worker aynı sonucu yazamıyor.
18. **HTTP neden transaction dışında?** Dakikalar sürebilen bir çağrı boyunca transaction açık kalırsa bağlantı ve kilit tutulur, havuz tükenir. Dış iş dışarıda yapılıyor; sonuç ve adım geçişi tek kısa transaction'da yazılıyor.
19. **Jitter neden?** Aynı anda hata alan worker'lar aynı anda tekrar denemesin. Yoksa hepsi birlikte CRM'in ortak rate limit'ine çarpar.
20. **Boş catch'ler neden?** İptal normal akış: adım bitince heartbeat iptal ediliyor, kapanışta worker döngüsü iptal ediliyor. Ayrı yakalamazsak genel `catch (Exception)` bunu hata diye loglar. `when` koşulu sayesinde sadece gerçek kapanış sessiz kalıyor.
21. **S1144'ü neden uygulamadın?** `CrmWork` üzerindeki `init` setter'larını Dapper kullanıyor. Sonar bunu göremiyor; silseydim eşleme bozulurdu. Araç önerisini kodu anlayarak değerlendirdim. 37 uyarının 8'ini düzelttim, 29'unu bilerek bıraktım.
22. **`temperature 0` neden garanti değil?** Sağlayıcı aynı cevabı garanti etmiyor. Bunu kendi verimizde gördük: `rec_004` saatini kaybetti, `rec_019` toplantı sayıldı. Prompt'u düzeltip iki kaydı 5'er kez sordum, ikisi de 5/5 oldu; bütün veri setini tekrarlamadım. Saat kaçarsa follow-up olur, ama yanlış ve olası bir saat yine rezerve edilir. Bunu Not done'a yazdım.
23. **`rec_013`, `rec_015` neden rezervasyon almadı?** Gereksinim "söylediğine uyan en erken slot" diyor, ama iki müşteri de hiç gün veya saat söylemiyor; çağrı saat sorusunda bitiyor. Uyacak bir şey olmadığı için rastgele slot yerine follow-up seçtim. Varsayımı DECISIONS'a yazdım. Karşı görüş: "kısıt yoksa en erken slot". Bu bir yorum farkı, değiştirmesi de `SlotSelector`'da küçük bir iş.
24. **Docker soruları:** Image kalıptır, container onun çalışan halidir. Volume veriyi container'dan ayrı tutar; `down -v` bu yüzden sıfırlar. `--scale worker=3` aynı image'dan 3 container açar, işleri kuyruk paylaştırır. Tek image üç rol: üç program aynı koddan çıkıyor, compose'da sadece `command` değişiyor.
25. **Temiz kapanış ve `docker kill` farkı?** `stop` önce SIGTERM gönderir: kod çalışır, iş hemen `pending`e döner, deneme sayılmaz. `kill` süreci aniden bitirir: kod çalışmaz, kayıt `processing` kalır, 2 dakikalık lease dolunca devralınır. İkisinde de kayıp yok, sadece bekleme farkı var.
26. **`rec_020` neden `failed`?** Ses yaklaşık 0,06 saniye. ElevenLabs `400 audio_too_short` döner, bu kalıcı hata olduğu için retry yapılmaz. `done` yapsaydık çağrı işlenmiş gibi görünürdü. Gereksinim "done veya nedeniyle failed" diyor: kayıt görünür, sebebi yazılı ve reprocess edilebilir.
