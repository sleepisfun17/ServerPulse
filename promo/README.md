# ServerPulse promo video

Films the real dashboard from `src/ServerPulse.Hub/wwwroot` with made-up computers. No Hub runs, no real computer is read and nothing leaves this PC.

Needs Node 22+, FFmpeg and Microsoft Edge (or set `CHROME_PATH`).

```sh
npm --prefix promo ci
node promo/sounds.mjs                 # the three sound sets
node promo/record.mjs                 # films every scene; add names such as pings or drops for less
node promo/build.mjs short --draft    # half size, for checking
node promo/build.mjs short            # 1080 x 1920
node promo/build.mjs tour             # 1920 x 1080
```

Add `--ja` to `record.mjs` and `build.mjs` for the Japanese videos: the dashboard, captions and end card are Japanese. Their scenes go to `clips/ja` and the videos end in `-ja`. The captions are in `translated` in `build.mjs`; they use Noto Sans JP, which comes with Windows 11.

| File | What it does |
| --- | --- |
| `app.mjs` | Product texts, the date shown, the chosen sound set, and the small web server |
| `hub.js` | Plays the Hub. Copied from `serverpulse/demo/hub.js` in the website's repository, with cues for the scenes |
| `record.mjs` | The scenes: what gets clicked, and when a computer goes offline |
| `build.mjs`, `video/` | Order, captions, camera, look and motion, rendered with [HyperFrames](https://github.com/heygen-com/hyperframes) |
| `sounds.mjs` | Makes every sound; no samples |

`clips`, `out`, `.work` and `node_modules` stay out of git. Close heavy programs while filming. The caption font is [IBM Plex Sans](https://github.com/IBM/plex) (SIL Open Font License 1.1).
