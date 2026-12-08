# CallPipeline – Yol Haritası

Bu dosya projenin **ilk tasarım planıdır**: kod yazılmadan önce hangi teknolojilerin, hangi mimarinin ve
hangi çözümlerin düşünüldüğünü gösterir. Hedef baştan beri aynıydı: **küçük ama çalışan ve iyi
gerekçelendirilmiş** bir sistem.

> **Planla sonuç arasındaki farklar:** Uygulamanın güncel hâli için [`notlar.md`](notlar.md) ve
> [`call-pipeline/DECISIONS.md`](call-pipeline/DECISIONS.md) esas alınmalı. Geliştirme sırasında planda değişenler:
> - .NET 8 → **.NET 10**
> - Groq Whisper → **ElevenLabs Scribe** (Groq yalnızca bilgi çıkarımında kullanıldı)
> - Ayrı bir `jobs` tablosu yok, kuyruk doğrudan `recordings` tablosu
> - `extractions` ve `step_log` tabloları yok (son hata `last_error`'da tutuluyor)
> - İsim maskeleme LLM'siz: isim listesi + kurallar
> - Maskeleme etiketleri İngilizce (`[NAME]`, `[PHONE]` …)
> - İkinci kiracı `acme` yerine `nova`
> - Plana ek olarak `status` ve `api-key` CLI komutları ile Swagger arayüzü

---

## 1. Teknoloji seçimi

| Konu | Seçim | Neden |
|---|---|---|
| Dil | **C# / .NET** | Güçlü tip sistemi, olgun ekosistem, hızlı geliştirme |
| Veritabanı | **PostgreSQL** | Row Level Security ile kiracı izolasyonu veritabanı seviyesinde |
| Kuyruk | **PostgreSQL tablosu** (`SELECT ... FOR UPDATE SKIP LOCKED`) | Ekstra servis yok; durum ve iş aynı transaction'da; worker çökmesine karşı lease ile güvenli |
| Speech-to-text | **Hosted STT API** (ücretsiz katman) | Türkçe destekli, hızlı, anahtar tabanlı; çalışırken anahtar bozulup düzeltilebilmeli |
| Bilgi çıkarımı (toplantı/şikâyet) | LLM, **JSON çıktı** | Türkçe doğal dil zamanlarını ("yarın öğleden sonra") yapılandırılmış veriye çevirmek için |
| Test | xUnit + **Testcontainers** (gerçek Postgres) | RLS ve kuyruk davranışı gerçek DB'de test edilmeli |
| Çalıştırma | **docker compose** | Tek komut: postgres + crm-mock + worker + api |

Değerlendirilen alternatifler (RabbitMQ/Redis kuyruğu, faster-whisper ile yerel model) ve neden seçilmedikleri
`DECISIONS.md`'de anlatılıyor.

---

## 2. Mimari

```
manifest.json ──► Ingest (CLI) ──► recordings tablosu (veri + kuyruk)
                                         │
                         ┌───────────────┴───────────────┐
                    Worker 1 … Worker N (docker compose --scale worker=3)
                         │
   Transcribe ──► Mask ──► Extract ──► SendToCrm ──► Done
   (STT API)    (regex +  (LLM JSON)   (bookings /
                 isimler)               complaints)
```

Her adımın çıktısı DB'ye yazılır. Bir adım başarısız olursa kayıt o adımda kalır; yeniden işleme **sadece o adımdan** başlar.

---

## 3. Veri modeli (ilk taslak)

Her tabloda `tenant_id` var. Hepsinde **RLS politikası**: `tenant_id = current_setting('app.tenant_id')`.

- **tenants**: id, name, api_key_hash
- **recordings**: id, tenant_id, file_path, call_time (manifest'ten), status, current_step, attempts, last_error, locked_by, locked_until, created_at, updated_at
- **transcripts**: recording_id, tenant_id, masked_text (ham metin saklanmaz)
- **extractions**: recording_id, tenant_id, has_meeting, requested_time_text, requested_start, requested_end, has_complaint, complaint_summary
- **meetings**: id, tenant_id, recording_id (UNIQUE), requested_text, requested_start/end, booked_slot, crm_booking_id, status (booked / needs_follow_up)
- **complaints**: id, tenant_id, recording_id (UNIQUE), summary, crm_complaint_id
- **step_log** (isteğe bağlı): recording_id, step, attempt, error, at → "neden başarısız oldu" geçmişi

Durumlar: `Pending → Transcribing → Transcribed → Masking → Masked → Extracting → Extracted → SendingToCrm → Done` ve `Failed` (hangi adımda, hangi hatayla).

---

## 4. Kritik konular ve çözümleri

### Hiçbir kayıt kaybolmasın
- Worker işi alırken `locked_by` ve `locked_until = now() + 2 dk` yazar, çalışırken düzenli **heartbeat** ile uzatır.
- Worker öldürülürse `locked_until` dolar, başka worker işi alır.
- İş seçimi: `SELECT ... WHERE status IN (bekleyen adımlar) AND (locked_until IS NULL OR locked_until < now()) FOR UPDATE SKIP LOCKED LIMIT 1` → iki worker aynı kaydı alamaz.

### Retry ve yeniden işleme
- Üçüncü taraf çağrılarında (STT, LLM, CRM) üstel bekleme + jitter ile **N deneme** (ör. 5).
- Hâlâ başarısızsa: `status = Failed`, `current_step` ve `last_error` doldurulur. Kayıt silinmez.
- Tek komut: `reprocess` → Failed kayıtları başarısız oldukları adıma geri koyar.

### Tekrar kayıt (duplicate) olmasın
- `meetings.recording_id` ve `complaints.recording_id` üzerinde **UNIQUE**.
- CRM'e göndermeden **önce** niyet DB'ye yazılır (status = sending); CRM'den dönen id kaydedilir. Yeniden denemede id varsa tekrar gönderilmez.
- CRM idempotency key destekliyorsa recording_id'den türetilmiş sabit bir anahtar gönderilir. Kalan risk `DECISIONS.md`'de açıkça yazılır.

### Doğru slot seçimi
- LLM sadece **ne istendiğini** çıkarır: tam zaman / zaman aralığı ("salı öğleden sonra") / belirsiz. Göreli ifadeler **manifest'teki çağrı zamanına** göre çözülür.
- Slotu **deterministik C# kodu** seçer (LLM değil):
  1. Tam zaman uygunsa onu al.
  2. Değilse o zamandan sonraki en erken uygun slot.
  3. Aralık verildiyse aralığa uyan en erken slot.
  4. Hiçbiri yoksa `needs_follow_up`.
- Slot bu arada başkası tarafından alınırsa (409 vb.) bir sonraki denenir.
- Bu fonksiyon bol unit testle korunur; doğru slot seçimi sistemin en kritik kurallarından.

### Kiracı izolasyonu ("yanlışlıkla bozulması zor")
- Uygulama seviyesinde filtre **yetmez**; **PostgreSQL RLS** kullanılır. Uygulama DB'ye RLS'i bypass edemeyen ayrı bir kullanıcıyla bağlanır (tablo sahibi olmayan rol).
- Her istekte/işte transaction başında `SET LOCAL app.tenant_id = ...`.
- API'de kiracı, `X-Api-Key` header'ından çözülür.
- Testler: (1) B kiracısının anahtarıyla A'nın kaydını isteyince 404; (2) **sorguda tenant filtresi unutulsa bile** RLS sayesinde A'nın verisi gelmez. İkinci test asıl gücü gösterir.
- İkinci kiracı, kendi test verisiyle (birkaç sahte transkript) seed edilir.

### Kişisel veri maskeleme
- Regex + doğrulama: telefon, e-posta, **TC kimlik (checksum)**, **kart no (Luhn)**, **IBAN (TR + 24 hane)**.
- İsimler regex ile zor; isim listesi ve/veya LLM ile maskelenir. Sınırlar `DECISIONS.md`'de.
- Maskelenmiş metin etiketlerle saklanır (`[NAME]`, `[PHONE]` …).
- Loglara ham transkript veya kişisel veri yazılmaz.

### Gizli bilgiler (secrets)
- Anahtarlar sadece `.env` içinde; `.env` .gitignore'da, `.env.example` commit'li.
- Her commit öncesi `git diff` ile anahtar sızmadığı kontrol edilir.

---

## 5. API / CLI (minimum)

- `GET /recordings` → kiracının kayıtları ve durumları
- `GET /recordings/{id}/transcript` → maskelenmiş transkript
- `GET /meetings`, `GET /complaints`
- CLI: `ingest` (manifest'i oku), `reprocess`, `status`

---

## 6. Geliştirme sırası

| Aşama | İş | Commit |
|---|---|---|
| **1** | CRM mock'un API'sini inceleme, solution yapısı, docker compose (postgres + crm-mock), DB şeması + RLS, manifest ingest | "schema + RLS + ingest" |
| **2** | Kuyruk + worker + lease/heartbeat, Transcribe adımı, retry, durum takibi; 2-3 worker ile deneme | "queue + transcribe" |
| **3** | Maskeleme, Extract (LLM JSON), slot seçim mantığı + unit testler, CRM entegrasyonu + idempotency | "crm integration" |
| **4** | API + CLI, reprocess, kiracı izolasyon testleri, `CHAOS=1` ile tüm veri setini çalıştırma, worker öldürme ve bozuk STT anahtarı denemesi | "api + tests + chaos run" |
| **5** | README (komutlar, worker sayısını artırma, örnek çıktı), DECISIONS.md, AI-Agents.md, **temiz bir klonla** baştan çalıştırma testi | "docs" |

---

## 7. AI kullanımı

- Geliştirme Claude Code ile **adım adım** yapıldı: her adımın kodu okundu, çalıştırıldı, anlaşılmayan satırlar soruldu.
- `AI-Agents.md` **ilerledikçe** dolduruldu: hangi prompt verildi, ne çıktı, ne **tutuldu / değiştirildi / reddedildi** ve neden.
- AI'ın yanlış yaptığı ve yakalanan yerler özellikle yazıldı (ör. "RLS'i bypass eden süper kullanıcıyla bağlanmıştı, düzeltildi").
- İlke: anlaşılmayan kod commit'lenmez; her satır savunulabilir olmalı.

---

## 8. Öncelik sırası

Tasarım kararlarında ve geliştirme sırasında şu öncelikler esas alındı:

1. Uçtan uca çalışma (docker compose up → tüm kayıtlar işlenir)
2. Kayıp yok + retry + reprocess
3. Duplicate yok
4. Kiracı izolasyonu + testi
5. Doğru slot seçimi
6. Maskeleme (isimler en son)
7. Dokümantasyon
