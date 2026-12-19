-- kiln.db の表の形（版 16）。見本の画面とテストで使う。本物は生成エンジンが作る（engine/crates/kiln-core/src/store.rs）
CREATE TABLE runs (
    id INTEGER PRIMARY KEY,
    prompt TEXT NOT NULL,
    target INTEGER NOT NULL,
    max_attempts INTEGER NOT NULL,
    status TEXT NOT NULL DEFAULT 'running',
    fired INTEGER NOT NULL DEFAULT 0,
    cracked INTEGER NOT NULL DEFAULT 0,
    bisque INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL,
    finished_at INTEGER
    , explore TEXT);
CREATE TABLE images (
    id INTEGER PRIMARY KEY,
    run_id INTEGER REFERENCES runs(id),
    path TEXT NOT NULL UNIQUE,
    verdict TEXT NOT NULL,
    reasons TEXT NOT NULL DEFAULT '[]',
    seed INTEGER,
    positive TEXT NOT NULL DEFAULT '',
    negative TEXT NOT NULL DEFAULT '',
    checkpoint TEXT,
    width INTEGER NOT NULL DEFAULT 0,
    height INTEGER NOT NULL DEFAULT 0,
    rating INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
    , auto_verdict TEXT, tags TEXT, steps INTEGER, cfg REAL, sampler TEXT, scheduler TEXT, loras TEXT, upscaled TEXT, review TEXT, file_deleted INTEGER NOT NULL DEFAULT 0, init_image TEXT, init_denoise REAL, combo TEXT, marks TEXT);
CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE recipes (
    id INTEGER PRIMARY KEY,
    name TEXT NOT NULL,
    body TEXT NOT NULL,
    base_model TEXT NOT NULL,
    tags TEXT NOT NULL DEFAULT '[]',
    note TEXT NOT NULL DEFAULT '',
    rating INTEGER NOT NULL DEFAULT 0,
    uses INTEGER NOT NULL DEFAULT 0,
    updated_at INTEGER NOT NULL
    );
CREATE TABLE wildcards (name TEXT PRIMARY KEY, items TEXT NOT NULL);
CREATE TABLE xy_runs (
    id INTEGER PRIMARY KEY,
    plan TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'running',
    created_at INTEGER NOT NULL
    );
CREATE TABLE xy_cells (
    xy_id INTEGER NOT NULL REFERENCES xy_runs(id) ON DELETE CASCADE,
    xi INTEGER NOT NULL,
    yi INTEGER NOT NULL,
    path TEXT,
    error TEXT,
    PRIMARY KEY (xy_id, xi, yi)
    );
CREATE TABLE workflows (
    id INTEGER PRIMARY KEY,
    name TEXT NOT NULL UNIQUE,
    json TEXT NOT NULL,
    created_at INTEGER NOT NULL
    );
CREATE TABLE queue (
    id INTEGER PRIMARY KEY,
    position INTEGER NOT NULL,
    label TEXT NOT NULL,
    target INTEGER NOT NULL,
    request TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    scheduled_at INTEGER,
    run_id INTEGER,
    message TEXT,
    created_at INTEGER NOT NULL
    , kind TEXT NOT NULL DEFAULT 'fire');
CREATE TABLE characters (
    id INTEGER PRIMARY KEY,
    name TEXT NOT NULL,
    base_model TEXT NOT NULL,
    tags TEXT NOT NULL,
    loras TEXT NOT NULL DEFAULT '[]',
    checkpoint TEXT,
    note TEXT NOT NULL DEFAULT '',
    updated_at INTEGER NOT NULL
    );
CREATE TABLE refs (
    id INTEGER PRIMARY KEY,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    post_id TEXT,
    page_url TEXT NOT NULL,
    file TEXT NOT NULL,
    thumb TEXT,
    width INTEGER NOT NULL DEFAULT 0,
    height INTEGER NOT NULL DEFAULT 0,
    nsfw_level TEXT NOT NULL DEFAULT '',
    author TEXT,
    base_model TEXT NOT NULL DEFAULT '',
    prompt TEXT NOT NULL DEFAULT '',
    negative TEXT NOT NULL DEFAULT '',
    gen TEXT NOT NULL DEFAULT 'null',
    saved_at INTEGER NOT NULL, favorite_at INTEGER,
    UNIQUE (source, source_id)
    );
CREATE TABLE ref_posts (
    source TEXT NOT NULL,
    post_id TEXT NOT NULL,
    title TEXT NOT NULL DEFAULT '',
    detail TEXT NOT NULL DEFAULT '',
    tags TEXT NOT NULL DEFAULT '[]',
    published_at TEXT,
    model_version_id TEXT,
    author_id TEXT,
    author TEXT,
    fetched_at INTEGER NOT NULL,
    PRIMARY KEY (source, post_id)
    );
CREATE TABLE ref_accounts (
    source TEXT NOT NULL,
    user_id TEXT NOT NULL,
    username TEXT NOT NULL,
    avatar TEXT,
    avatar_key TEXT,
    fetched_at INTEGER NOT NULL,
    PRIMARY KEY (source, user_id)
    );
CREATE TABLE rokuro_jobs (
    id INTEGER PRIMARY KEY,
    label TEXT NOT NULL,
    request TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'running',
    shaped INTEGER NOT NULL DEFAULT 0,
    slumped INTEGER NOT NULL DEFAULT 0,
    failed INTEGER NOT NULL DEFAULT 0,
    message TEXT,
    created_at INTEGER NOT NULL,
    finished_at INTEGER
    );
CREATE TABLE clips (
    id INTEGER PRIMARY KEY,
    job_id INTEGER,
    source_kind TEXT NOT NULL,
    source_id INTEGER,
    source_path TEXT,
    parent_clip_id INTEGER,
    path TEXT NOT NULL,
    thumb_path TEXT,
    last_frame_path TEXT,
    width INTEGER NOT NULL,
    height INTEGER NOT NULL,
    frames INTEGER NOT NULL,
    fps INTEGER NOT NULL,
    tier TEXT NOT NULL,
    model TEXT,
    motion TEXT NOT NULL,
    negative TEXT,
    seed INTEGER,
    steps INTEGER,
    cfg REAL,
    fast INTEGER NOT NULL DEFAULT 0,
    segments INTEGER NOT NULL DEFAULT 1,
    verdict TEXT NOT NULL,
    reasons TEXT NOT NULL DEFAULT '[]',
    metrics TEXT,
    gate_verdict TEXT NOT NULL,
    adopted INTEGER NOT NULL DEFAULT 0,
    rating INTEGER NOT NULL DEFAULT 0,
    elapsed_ms INTEGER,
    file_deleted INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
    );
CREATE INDEX images_verdict ON images(verdict, created_at);
CREATE INDEX refs_post ON refs(source, post_id);
CREATE INDEX refs_saved ON refs(saved_at);
CREATE INDEX ref_accounts_name ON ref_accounts(source, username);
CREATE INDEX refs_author ON refs(source, author);
CREATE INDEX clips_source ON clips(source_kind, source_id);
CREATE INDEX clips_job ON clips(job_id);
CREATE TABLE app_jobs (
    job TEXT PRIMARY KEY,
    app TEXT NOT NULL,
    queue_id INTEGER NOT NULL,
    run_id INTEGER,
    message TEXT,
    created_at INTEGER NOT NULL
    );
CREATE TABLE app_images (
    id INTEGER PRIMARY KEY,
    job TEXT NOT NULL REFERENCES app_jobs(job) ON DELETE CASCADE,
    path TEXT NOT NULL UNIQUE,
    verdict TEXT NOT NULL,
    seed INTEGER,
    width INTEGER NOT NULL DEFAULT 0,
    height INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
    );
CREATE INDEX app_images_job ON app_images(job);
PRAGMA user_version=16;
