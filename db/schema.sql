-- PowerBay: esquema SQLite de la biblioteca (un solo usuario, local).
-- Tiempos: epoch en milisegundos UTC (INTEGER). Rutas: UTF-8, tal como las devuelve el SO.
-- La app .NET es dueña de la BD; el core C++ no la toca.
PRAGMA foreign_keys = ON;
PRAGMA journal_mode = WAL;
PRAGMA user_version = 2;

CREATE TABLE library_roots (            -- "Select Folders"
  id          INTEGER PRIMARY KEY,
  path        TEXT NOT NULL UNIQUE,
  enabled     INTEGER NOT NULL DEFAULT 1 CHECK (enabled IN (0,1)),
  last_scan_at INTEGER
);

CREATE TABLE folders (                  -- árbol para "Folders" y "Folders Hierarchy"
  id        INTEGER PRIMARY KEY,
  root_id   INTEGER NOT NULL REFERENCES library_roots(id) ON DELETE CASCADE,
  parent_id INTEGER REFERENCES folders(id) ON DELETE CASCADE,
  path      TEXT NOT NULL UNIQUE,
  name      TEXT NOT NULL
);
CREATE INDEX folders_parent ON folders(parent_id);
CREATE INDEX folders_root   ON folders(root_id);

CREATE TABLE artists (
  id        INTEGER PRIMARY KEY,
  name      TEXT NOT NULL,
  sort_name TEXT NOT NULL,
  UNIQUE (name)
);
CREATE TABLE genres    (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);
CREATE TABLE composers (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);

CREATE TABLE albums (
  id              INTEGER PRIMARY KEY,
  title           TEXT NOT NULL,
  album_artist_id INTEGER REFERENCES artists(id) ON DELETE SET NULL,
  year            INTEGER,
  art_hash        TEXT,                -- sha256 de la portada en caché (ver art_cache)
  UNIQUE (title, album_artist_id)
);
CREATE INDEX albums_artist ON albums(album_artist_id);

CREATE TABLE tracks (
  id            INTEGER PRIMARY KEY,
  path          TEXT NOT NULL,
  folder_id     INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
  -- Un archivo CUE+imagen genera N filas con el mismo path y distinto cue_start_ms
  cue_start_ms  INTEGER NOT NULL DEFAULT 0,
  cue_end_ms    INTEGER,                -- NULL = hasta el final
  title         TEXT NOT NULL,
  artist_id     INTEGER REFERENCES artists(id)   ON DELETE SET NULL,
  album_id      INTEGER REFERENCES albums(id)    ON DELETE SET NULL,
  genre_id      INTEGER REFERENCES genres(id)    ON DELETE SET NULL,
  composer_id   INTEGER REFERENCES composers(id) ON DELETE SET NULL,
  track_no      INTEGER,
  disc_no       INTEGER,
  year          INTEGER,
  duration_ms   INTEGER NOT NULL CHECK (duration_ms >= 0),
  codec         TEXT NOT NULL,          -- flac, mp3, opus...
  sample_rate   INTEGER NOT NULL,
  bit_depth     INTEGER,
  channels      INTEGER NOT NULL,
  bitrate_kbps  INTEGER,
  size_bytes    INTEGER NOT NULL,
  mtime_ms      INTEGER NOT NULL,       -- para re-escaneo incremental
  rg_track_gain_db REAL, rg_track_peak REAL,
  rg_album_gain_db REAL, rg_album_peak REAL,
  rating        INTEGER NOT NULL DEFAULT 0 CHECK (rating BETWEEN 0 AND 5),
  play_count    INTEGER NOT NULL DEFAULT 0,
  last_played_at INTEGER,
  added_at      INTEGER NOT NULL,
  UNIQUE (path, cue_start_ms)
);
CREATE INDEX tracks_folder   ON tracks(folder_id);
CREATE INDEX tracks_artist   ON tracks(artist_id);
CREATE INDEX tracks_album    ON tracks(album_id, disc_no, track_no);
CREATE INDEX tracks_genre    ON tracks(genre_id);
CREATE INDEX tracks_composer ON tracks(composer_id);
CREATE INDEX tracks_year     ON tracks(year);
CREATE INDEX tracks_played   ON tracks(play_count DESC);   -- Most Played
CREATE INDEX tracks_rating   ON tracks(rating DESC);       -- Top Rated

-- Búsqueda: tabla FTS5 externa, sincronizada por triggers.
CREATE VIRTUAL TABLE tracks_fts USING fts5(title, artist, album, tokenize='unicode61 remove_diacritics 2');  -- rowid = tracks.id

CREATE TABLE playlists (
  id         INTEGER PRIMARY KEY,
  name       TEXT NOT NULL UNIQUE,
  kind       TEXT NOT NULL DEFAULT 'local',
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL
);
CREATE TABLE playlist_items (
  playlist_id INTEGER NOT NULL REFERENCES playlists(id) ON DELETE CASCADE,
  position    INTEGER NOT NULL,
  track_id    INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
  PRIMARY KEY (playlist_id, position)
);
CREATE INDEX playlist_items_track ON playlist_items(track_id);

CREATE TABLE playlist_remote_items (
  playlist_id INTEGER NOT NULL REFERENCES playlists(id) ON DELETE CASCADE,
  position    INTEGER NOT NULL,
  service     TEXT NOT NULL,
  remote_id   TEXT NOT NULL,
  title       TEXT NOT NULL,
  artist      TEXT NOT NULL DEFAULT '',
  album       TEXT,
  duration_ms INTEGER NOT NULL DEFAULT 0,
  isrc        TEXT,
  cover_url   TEXT,
  PRIMARY KEY (playlist_id, position)
);

CREATE TABLE queue_items (               -- cola actual (persistente)
  position INTEGER PRIMARY KEY,
  track_id INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE
);
CREATE TABLE queue_state (               -- fila única: dónde estaba el usuario
  id            INTEGER PRIMARY KEY CHECK (id = 1),
  current_pos   INTEGER,
  position_ms   INTEGER NOT NULL DEFAULT 0,
  repeat_mode   TEXT NOT NULL DEFAULT 'off' CHECK (repeat_mode IN ('off','all','one')),
  shuffle       INTEGER NOT NULL DEFAULT 0 CHECK (shuffle IN (0,1))
);
INSERT INTO queue_state (id) VALUES (1);

CREATE TABLE bookmarks (
  id          INTEGER PRIMARY KEY,
  track_id    INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
  position_ms INTEGER NOT NULL CHECK (position_ms >= 0),
  created_at  INTEGER NOT NULL,
  UNIQUE (track_id, position_ms)
);

-- Presets de EQ: bandas en JSON (formato propio; ver architecture.md §EQ)
CREATE TABLE eq_presets (
  id         INTEGER PRIMARY KEY,
  name       TEXT NOT NULL,
  source     TEXT NOT NULL DEFAULT 'user',   -- 'user' | 'builtin' | 'autoeq'
  kind       TEXT NOT NULL CHECK (kind IN ('graphic','parametric')),
  preamp_db  REAL NOT NULL DEFAULT 0,
  bands      TEXT NOT NULL CHECK (json_valid(bands)),  -- [{"type":"peak|lowshelf|highshelf","freq":1000,"q":0.7,"gain":2.5}]
  UNIQUE (name, source)
);
CREATE INDEX eq_presets_name ON eq_presets(name);

CREATE TABLE settings (                  -- clave/valor; claves = nombres de settings-matrix.md cuando aplique
  key   TEXT PRIMARY KEY,
  value TEXT NOT NULL
);

CREATE TABLE art_cache (
  hash   TEXT PRIMARY KEY,              -- sha256 de los bytes
  path   TEXT NOT NULL,                 -- archivo en %LOCALAPPDATA%\PowerBay\art\
  width  INTEGER, height INTEGER
);
