# Contrato de Sidecars (`pb-tidal`, `pb-spotify` y `pb-youtube`)

PowerBay ejecuta cada integración de streaming como un proceso hijo independiente en Rust, sin código ni crates compartidas entre sí:

- `tools/pb-tidal.exe`
- `tools/pb-spotify.exe`
- `tools/pb-youtube.exe`

## 1. Ciclo de vida y seguridad

1. **Arranque:** PowerBay inicia el binario correspondiente sin pasar secretos por línea de comandos (`argv`).
2. **Binding local:** el sidecar abre un servidor HTTP escuchando exclusivamente en `127.0.0.1:0` (puerto efímero elegido por el SO) y genera un token aleatorio de 32 bytes (hex) por arranque.
3. **Handshake por `stdout`:** apenas el socket queda escuchando, imprime **una única línea JSON** en `stdout` y hace `flush`:
   ```json
   {"port":54321,"token":"a1b2c3..."}
   ```
   Todos los logs de diagnóstico van exclusivamente a `stderr`.
4. **Cierre automático por `stdin`:** el sidecar mantiene un hilo leyendo `stdin`. Cuando PowerBay cierra `stdin` (cierre normal o caída del proceso padre), el sidecar detiene el servidor HTTP y finaliza en menos de 1 s.
5. **Autenticación de requests:** toda petición HTTP (incluidas las URLs de audio pasadas a FFmpeg) debe incluir `?t=<token>` en la query o la cabecera `X-PB-Token: <token>`. Cualquier llamada sin token válido responde `401 Unauthorized`.

## 2. Endpoints HTTP comunes

### Salud y sesión
- `GET /health`
  - Respuesta `200`: `{"ok":true,"signedIn":true,"user":"nombre","tier":"hifi|premium|free|unknown"}`
- `POST /auth/restore`
  - Recibe JSON con el estado de sesión cifrado/guardado por PowerBay en `Vault` (refresh token / blob de credenciales).
- `POST /auth/logout`
  - Limpia la sesión en memoria del sidecar.

### Auth específica de TIDAL (`pb-tidal`)
- `POST /auth/device/start`
  - Inicia OAuth Device Code (`link.tidal.com`) al estilo `cliamp`.
  - Respuesta `200`: `{"deviceCode":"...","userCode":"ABCDE","verificationUri":"https://link.tidal.com/ABCDE","expiresIn":300,"interval":5}`
- `POST /auth/device/poll`
  - Body: `{"deviceCode":"..."}`
  - Respuesta `200`: `{"status":"pending|ok|expired","user":"...","session":{...}}`

### Auth específica de Spotify (`pb-spotify`)
- `POST /auth/start`
  - Inicia el flujo OAuth interactivo manejado por `pb-spotify` y devuelve `{"authUrl":"...","pending":true}` (o completa tras callback).
- `GET /auth/status`
  - Respuesta `200`: `{"status":"pending|ok|error","user":"...","tier":"premium|free","error":null,"session":{...}}`

### Búsqueda y biblioteca
- `GET /search?q=<query>&type=<tracks|albums|artists|playlists>&limit=25`
  - Respuesta `200`:
    ```json
    {
      "tracks": [{"id":"...","title":"...","artist":"...","album":"...","durationMs":210000,"isrc":"...","coverUrl":"..."}],
      "albums": [{"id":"...","title":"...","artist":"...","trackCount":12,"year":2020,"coverUrl":"..."}],
      "artists": [{"id":"...","name":"...","coverUrl":"..."}],
      "playlists": [{"id":"...","name":"...","owner":"...","trackCount":30,"coverUrl":"..."}]
    }
    ```
- `GET /library/playlists` → lista de `{id, name, count, coverUrl}` (incluye `"liked"` para canciones favoritas).
- `GET /library/tracks` → pistas favoritas (`{tracks:[...]}`).
- `GET /playlists/{id}/tracks` → pistas de una playlist.
- `GET /albums/{id}/tracks` → pistas de un álbum.
- `GET /artists/{id}/tracks` → canciones principales del artista.

### Audio directo
- `GET /resolve/{track_id}`
  - Obtiene la URL de reproducción local y los metadatos reales del stream.
  - Respuesta `200`:
    ```json
    {
      "streamUrl": "http://127.0.0.1:54321/stream/12345?t=...",
      "codec": "flac",
      "sampleRate": 48000,
      "bitDepth": 24,
      "bitrateKbps": 1620,
      "durationMs": 215000,
      "expiresAt": null
    }
    ```
  - En Spotify Free (sin permiso de audio directo), responde `403` con `{"error":"premium_required","message":"..."}` para disparar el fallback a `yt-dlp`.
- `GET /stream/{track_id}?t=<token>`
  - Sirve el flujo de audio continuo compatible con FFmpeg (`audio/flac`, `audio/mp4`, `audio/ogg`, etc.).
  - Soporta `Accept-Ranges: bytes`, `Content-Length` y respuestas `206 Partial Content`.
  - Mantiene un caché LRU en memoria/disco temporal de las últimas pistas resueltas para que `seek` y `powerbay_waveform` lean al instante sin redescargar desde el proveedor.

### Letras
- `GET /lyrics/{track_id}`
  - Respuesta `200`: `{"syncedLrc":"[00:12.34] ...","plain":"...","source":"tidal|spotify"}`
  - Respuesta `404`: sin letra disponible en el servicio (PowerBay continúa con LRCLIB).
