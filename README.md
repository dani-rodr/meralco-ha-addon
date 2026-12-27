# Meralco Bill

A Home Assistant app (add-on) that reads **your own** bill from [My Meralco](https://mymeralco.com.ph) and publishes it as sensors over MQTT: amount due, due date, kWh, rate, meter reading, next reading date and every charge.

For Meralco's general published rates, see [meralco-ph](https://github.com/rairulyle/meralco-ph). This one is about your account.

## How it works

1. You sign in once, on the add-on's page in Home Assistant. A real browser opens there, so Google sign-in and the OTP work as usual.
2. The add-on keeps the resulting session and renews it by itself. It never sees your Google password.
3. On a schedule (daily by default) it reads your bill and publishes it over MQTT.

It only ever reads. It cannot pay bills or change anything on your account.

## Install

1. **Settings > Apps > App store > ⋮ > Repositories**, and add `https://github.com/dani-rodr/meralco-ha-addon`.
2. Install **Meralco Bill** and start it. The first build takes a while, because it includes Chromium.
3. Open **Meralco Bill** in the sidebar and choose **Sign in**.

It needs the Mosquitto broker and the MQTT integration. See [DOCS.md](DOCS.md) for the entities, options and example automations.

## Disclaimer

Unofficial, and not affiliated with Meralco. It uses the private API behind the My Meralco app, which can change or stop working at any time.

MIT License. Bundles [noVNC](https://github.com/novnc/noVNC) 1.7.0 (MPL-2.0).
