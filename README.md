# Bulk Clipper for VLC

Cut clips out of a video in bulk.

## Get started

1. Install [VLC](https://www.videolan.org/vlc/) if you don't already have it.
2. Go to [Releases](../../releases), download the `.zip`, and unzip it anywhere.
3. Run `VlcBulkClipper.exe`.

> Windows may show a blue "Windows protected your PC" popup the first time, since this
> app isn't code-signed. Click **More info → Run anyway**.

## Using it

1. Click **Open Video** and pick a video.
2. Play it, click **Mark IN** where a clip should start, **Mark OUT + Add** where it
   should end. Repeat for as many clips as you want.
3. Click **Export All**. Your clips land in the output folder shown in the app.

Click **Preview Clip** on any queued clip to watch just that part before exporting.

### Shortcuts

| Key | Does |
| --- | --- |
| `Ctrl+Alt+I` | Mark IN |
| `Ctrl+Alt+O` | Mark OUT + add clip |
| `Ctrl+Alt+P` | Preview selected clip |
| `Ctrl+Alt+E` | Export all |

## For developers

<details>
<summary>Build and run from source</summary>

Needs the .NET 9 SDK, and [ffmpeg](https://ffmpeg.org/) on PATH.

```
cd companion/VlcBulkClipper
dotnet run
```

The app talks to VLC over its own built-in HTTP control interface (`--extraintf http`)
rather than any VLC source/plugin changes, and exports clips with `ffmpeg`.

</details>

## License

[MIT](https://opensource.org/licenses/MIT).
