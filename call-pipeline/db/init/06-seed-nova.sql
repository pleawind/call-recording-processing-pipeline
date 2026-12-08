-- A second tenant with its own small data set, so isolation can be seen on real tables. Its calls are
-- already processed (there is no audio), so workers never pick them up. Recording ids overlap with
-- callpipeline's on purpose: ids are only unique within a tenant.
INSERT INTO tenants (id, name) VALUES ('nova', 'Nova Sigorta');

INSERT INTO recordings (tenant_id, id, file_path, language, recorded_at, status, step) VALUES
    ('nova', 'rec_001', 'seed/nova/rec_001.wav', 'tr', '2026-10-29 10:15+03', 'done', 'done'),
    ('nova', 'rec_002', 'seed/nova/rec_002.wav', 'tr', '2026-10-29 14:40+03', 'done', 'done');

INSERT INTO transcripts (tenant_id, recording_id, masked_text, stt_provider, pii_counts) VALUES
    ('nova', 'rec_001', 'Nova Sigorta, ben [NAME]. Poliçemi yenilemek için bir görüşme istiyorum, uygun zamanı sonra bildireceğim.', 'seed', '{"NAME": 1}'),
    ('nova', 'rec_002', 'Merhaba, hasar dosyamın durumunu öğrenmek istiyorum. E-posta adresim [EMAIL]. Teşekkürler.', 'seed', '{"EMAIL": 1}');

INSERT INTO meetings (tenant_id, recording_id, requested_text, status) VALUES
    ('nova', 'rec_001', '(no time mentioned)', 'needs_follow_up');
