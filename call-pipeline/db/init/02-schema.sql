CREATE TABLE tenants (
    id         text PRIMARY KEY CHECK (id ~ '^[a-z0-9_-]+$'),
    name       text NOT NULL,
    api_key_hash text UNIQUE,        -- SHA-256 of the tenant's API key; the key itself is never stored
    created_at timestamptz NOT NULL DEFAULT now()
);

-- One row per call. It is also the queue item: status says where the job is,
-- step says which pipeline step runs next (or failed, when status = 'failed').
CREATE TABLE recordings (
    tenant_id       text NOT NULL REFERENCES tenants(id),
    id              text NOT NULL,
    file_path       text NOT NULL,
    audio_sha256    text,
    duplicate_of    text,
    language        text NOT NULL,
    recorded_at     timestamptz NOT NULL,
    status          text NOT NULL DEFAULT 'pending'
                    CHECK (status IN ('pending', 'processing', 'done', 'failed')),
    step            text NOT NULL DEFAULT 'transcribe'
                    CHECK (step IN ('transcribe', 'mask', 'extract', 'crm', 'done')),
    attempts        int  NOT NULL DEFAULT 0,
    last_error      text,
    next_attempt_at timestamptz NOT NULL DEFAULT now(),
    locked_by       text,
    locked_until    timestamptz,
    created_at      timestamptz NOT NULL DEFAULT now(),
    updated_at      timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id)
);

CREATE INDEX recordings_queue_idx ON recordings (next_attempt_at)
    WHERE status IN ('pending', 'processing');

-- raw_text is cleared in the same transaction that writes masked_text.
CREATE TABLE transcripts (
    tenant_id    text NOT NULL,
    recording_id text NOT NULL,
    raw_text     text,
    masked_text  text,
    stt_provider text NOT NULL,
    pii_counts   jsonb,
    created_at   timestamptz NOT NULL DEFAULT now(),
    updated_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, recording_id),
    FOREIGN KEY (tenant_id, recording_id) REFERENCES recordings (tenant_id, id)
);

-- At most one meeting request per call. Written by the extract step as 'pending',
-- completed by the crm step.
CREATE TABLE meetings (
    tenant_id         text NOT NULL,
    recording_id      text NOT NULL,
    requested_text    text NOT NULL,
    requested_start   timestamptz,
    requested_end     timestamptz,
    booked_slot_start timestamptz,
    crm_booking_id    text,
    status            text NOT NULL DEFAULT 'pending'
                      CHECK (status IN ('pending', 'booked', 'needs_follow_up')),
    created_at        timestamptz NOT NULL DEFAULT now(),
    updated_at        timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, recording_id),
    FOREIGN KEY (tenant_id, recording_id) REFERENCES recordings (tenant_id, id)
);

CREATE TABLE complaints (
    tenant_id        text NOT NULL,
    recording_id     text NOT NULL,
    summary          text NOT NULL,
    crm_complaint_id text,
    status           text NOT NULL DEFAULT 'pending'
                     CHECK (status IN ('pending', 'sent')),
    created_at       timestamptz NOT NULL DEFAULT now(),
    updated_at       timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, recording_id),
    FOREIGN KEY (tenant_id, recording_id) REFERENCES recordings (tenant_id, id)
);
