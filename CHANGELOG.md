# Changelog

## 0.1.1

- Fix a page that did nothing when you pressed Sign in: it waited for a video decoder test that never finishes on some devices.
- Load the screen viewer as one file, only when it is needed, and with versioned addresses so proxies cannot serve an old copy.
- Say what is wrong when the browser's picture cannot reach your device, and write page errors to the add-on log.

## 0.1.0

- First version. Sign in to My Meralco (Google and OTP included) in a browser on the add-on's page.
- Session renewal without the browser, at least once a day.
- Bill amount, real cost, credits, kWh, rate, meter reading, dates and charges over MQTT discovery.
- Cron schedule for checks, daily by default, and a posting-delay sensor to help choose a narrower one.
