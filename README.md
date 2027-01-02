# AlbumSaver

## Optional yt-dlp authentication

Docker Compose mounts the host directory `./cookies` read-only at `/app/cookies`.
Without a usable file, audio, metadata and playlist calls run anonymously.
Existing Telegram cache hits skip yt-dlp.

### Install or renew cookies

1. Revoke any session whose credentials were previously committed to Git. Removing files from the current branch leaves earlier commits intact.
2. Export a fresh, YouTube-only Netscape cookie file following the [yt-dlp YouTube cookie instructions](https://github.com/yt-dlp/yt-dlp/wiki/Extractors#exporting-youtube-cookies). Treat it like a password.
3. From the Compose directory, replace the file atomically on the host. Ensure the container user has read access.

```sh
install -d -m 700 ./cookies
install -m 600 /secure/path/to/export.txt ./cookies/cookies.txt.new &&
  mv -f ./cookies/cookies.txt.new ./cookies/cookies.txt
```

Repeat the export and replacement when the session expires. An external job can also supply the replacement. AlbumSaver reloads the file without a restart. It cannot issue new Google sessions or extend expired cookies.

On a login error, the service checks for changed credentials and retries once if available. If renewal fails or the new credentials are rejected, it makes one anonymous attempt. An unchanged rejected file is skipped during cooldown. Replacing it takes effect on the next call, even during cooldown. Unrelated errors, including a generic HTTP 403, do not trigger authentication retries.

### Configuration

Set these ASP.NET Core environment variables on the backend to override the defaults.

| Variable | Default | Meaning |
| --- | --- | --- |
| `YtDlp__CookiesEnabled` | `true` | Set to `false` for anonymous access only. |
| `YtDlp__CookiesPath` | `/app/cookies/cookies.txt` | Cookie file path inside the backend. |
| `YtDlp__CookieRetryCooldownMinutes` | `15` | Delay before reusing an unchanged rejected file. |
| `YtDlp__MaxConcurrentProcesses` | `1` | Maximum number of simultaneous yt-dlp processes. |

Multiple HTTP requests can be processed at the same time. By default only one yt-dlp process runs at a time, so parallel requests wait for each other instead of starting several heavy Python processes and exhausting container memory. Increase the value only if the host has enough RAM.

The backend installs QuickJS (quickjs-ng) instead of Deno. yt-dlp receives the cookie file directly via `--cookies` and uses `--js-runtimes quickjs` to solve YouTube's JavaScript challenges; authentication still comes from the cookie file.

The backend needs writable temporary storage for one audio file per concurrent download or upload and a private cookie copy per authenticated process. Audio files are deleted when their streams close, including on retries and cancellation. The mounted cookie file stays read-only. Keep credentials outside Git and the Docker build context.

Run `dotnet test AlbumSaver.sln` with the .NET 8 SDK. Tests use synthetic cookies and fake yt-dlp and Telegram responses.
