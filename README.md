# Jellyfin Podcast RSS Plugin

A Jellyfin plugin to publish Jellyfin music albums as RSS podcast feeds, allowing you or other users to subscribe to them in external podcast apps (Apple Podcasts, etc). Each track becomes an episode in your podcast app.

The Podcast RSS plugin runs inside Jellyfin to generate the RSS feed and serve the audio to external clients. It also keeps the generated RSS feeds automatically updated when the contents of their underlying albums change: a track newly added to a tracked album becomes a new episode in your external podcast app.

No separate service needs to be set up, and listeners don’t need a Jellyfin account. With the plugin, regular podcast apps can subscribe, stream, seek, and download the original audio even though they lack the ability to sign into your Jellyfin server.

The plugin allows you to specify whether each podcast is serial or episodic and sets episode dates automatically based on the date metadata associated with the track in Jellyfin, or, as an alternative fallback, based on the track order.  

>[!NOTE]
>This plugin generates RSS feeds and serves audio from your Jellyfin server to external apps that support RSS feeds. It doesn't work the other way: you cannot download external RSS feeds or their associated content to your Jellyfin server using this plugin. 

![Podcast RSS flow from a Jellyfin music album to an external podcast app](docs/podcast-flow.svg)

## Features

- Publish a Jellyfin music album as an RSS podcast feed. Each track becomes an episode.
- Stream original MP3 and AAC (M4A/M4B) audio directly from Jellyfin in your podcast app.
- The plugin automatically updates your podcast feed when the underlying Jellyfin album changes.
- Optionally, protect feeds with a secret token to ensure access is restricted to authenticated requests. This is primarily useful if your Jellyfin instance is accessible from the open internet.

## Screenshot

![Podcast RSS global settings and feed cards for The Science of Deduction and A Study in Scarlet](docs/images/podcast-rss-holmes-settings.png)

## Installation

### Install from the plugin catalog (recommended)

1. In Jellyfin, go to **Dashboard → Plugins → Repositories** and select **Manage Repositories**, and then **+ New Repository**.
2. Enter `Podcast RSS` as the repository name, paste the following URL into **Repository URL**, and select **Save**:

   ```text
   https://raw.githubusercontent.com/stevenwhitlow/jellyfin-podcast-rss-plugin/main/manifest.json
   ```

3. Go to **Dashboard → Plugins → Catalog**, select **Podcast RSS**, and choose **Install**.
4. Restart Jellyfin, then open **Dashboard → Plugins → Podcast RSS** to [configure your feeds](#configure).

If you installed the plugin manually, you can add the repository without uninstalling it. 

### Manual install

1. Stop Jellyfin.
2. Extract the release ZIP into a dedicated folder under Jellyfin's plugin directory.
3. Start Jellyfin and open **Dashboard → Plugins → Podcast RSS**.

### Build from source

```sh
dotnet restore --locked-mode
dotnet test -c Release --no-restore
bash scripts/package.sh
```

The release ZIP is written to `dist/PodcastRSS.zip`. It contains only the plugin DLL and `meta.json`. The plugin can then be installed manually.

## Configure
>[!TIP]
> Some external podcast apps may require that a RSS feed is served via HTTPS in order to subscribe to it.
>
> Some apps fetch user-added feeds server-side instead of client-side. For these apps to work, your Jellyfin server must be accessible to the open internet. Alternatively, you could expose only the files served by this plugin, inside e.g. `https://jellyfin.example.com/PodcastRSS/`.

1. Open the plugin settings page.
2. Choose **Edit URL**, enter the external address podcast clients can reach (e.g. `https://jellyfin.example.com`) and select **Save URL**.
3. Choose **Add feed**, select a music album, confirm the slug, choose the feed type and date policy, and save the feed.
4. Choose the authentication mode. **Secret token** is the default. **None** should be used only for deployments where access to the Jellyfin instance is restricted to trusted networks.
5. Turn on **Enable Podcast RSS**, save settings, and copy the subscription URL into your podcast app of choice.
