# AGENTS.md

Guidance for AI coding agents working in this repo.

## What this is

A Home Assistant add-on (C#, .NET 10) that reads the owner's own bill from My Meralco and publishes it over MQTT.
User-facing docs are `README.md` and `DOCS.md`.

## Commands (through mise)

- `mise run build`, `mise run test`, `mise run format`, `mise run docker`
- `mise run parse -- bill.pdf` prints what the parser reads from a bill. Never commit a real bill (`*.pdf` is ignored).

## How it fits together

- `Login/LoginBrowser` runs Xvfb, openbox, x11vnc and Chromium only while someone signs in. `Web/WebUi` carries VNC to noVNC on the ingress page.
- `Login/SessionCapture` learns the tokens, device id, headers and **renewal URL** from the app's own traffic. The URL is not hardcoded:
  after sign-in the browser is reloaded once and one bill request gets a local "token expired" answer, so the app shows how it renews.
- `Meralco/MeralcoApi` makes the plain HTTP calls and renews. `Meralco/BillPdfReader` finds values by their position next to printed labels.
- `HomeAssistant/MeterTracker` keeps the owner's own meter helpers right. It takes energy at noon from long-term statistics, so late runs give the same answer.
- `Polling/BillPoller` runs the schedule and publishes through `Mqtt/MqttPublisher`.

## Rules

- **Read-only on Meralco.** `MeralcoApi` sends only GET requests. Never add calls that pay, enroll or change a profile (`payment/url`, `payment/` and the like). Reading `payment/transactions` is fine.
- **Never attach DevTools outside the My Meralco site**, and never store or log what the user types.
- **Privacy**: no tokens, account numbers, names or addresses in logs, MQTT, tests or commits. Use `Json.Shape` to log unexpected answers.
- **Token rotation**: save a new refresh token before using the new session.
- The API is undocumented. The field names come from the web app's code, so read them tolerantly (`Shared/Json`).
- **Stay on .NET 10**: the owner's HA VM uses a `kvm64` CPU, and .NET 11 needs x86-64-v2.
- Options go in `config.yaml` (options and schema), `AddonOptions`, `translations/en.yaml` and `DOCS.md`. A test checks the first two agree.

## Releasing

Bump `version` in `config.yaml` and `<Version>` in `Directory.Build.props`, and add a `CHANGELOG.md` entry (a test checks all three). Home Assistant offers the update once it is on `main`.
