# Discord notifications (optional)

Off by default. Most setups do not need it; the dashboard shows alerts on its own.

The Hub can post alert and recovery transitions to a Discord channel. In Discord, open the channel settings, choose **Integrations**, create a webhook, and copy its URL. Anyone holding that URL can post to the channel, so prefer supplying it through the `Hub__Notifications__DiscordWebhookUrl` environment variable of the Hub service over writing it into `appsettings.json` (`Hub:Notifications:DiscordWebhookUrl`). An empty value disables notifications. The Hub refuses to start unless the value is an `https://discord.com/api/webhooks/` or `https://discordapp.com/api/webhooks/` URL. Restart the Hub after changing it, and allow it outbound HTTPS access to Discord.

Transitions that arrive within about five seconds are sent together, with up to ten per message. Raised alerts are red and recoveries are green. Alerts muted on the dashboard are not sent. The Hub honors Discord rate limits and drops a message after a few failed attempts, logging a warning when delivery starts failing. Delivery is best effort: queued notifications are held in memory and are lost when the Hub stops.
