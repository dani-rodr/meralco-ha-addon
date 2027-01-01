# Changelog

## 0.1.19

- Your payments are on the page, read from the app's Payment History. You get a notification when Meralco receives one, checked every hour (new option `notify_payment`).
- **Paid in advance** now comes from that list, so the option `advance_entity` is gone.
- New sensors `sensor.meralco_bill_last_payment` and `sensor.meralco_bill_last_payment_date`.
- With `log_level: debug`, `api/debug?path=…` shows which fields a Meralco list has, without values.

## 0.1.18

- Tries to read the Payment History (debug log only).

## 0.1.17

- Looks up where the My Meralco app gets its Payment History from (debug log only), to show your payments later.

## 0.1.16

- Payments in advance now come from your own sensor (new option `advance_entity`, for example a Meralco account in a wallet app) instead of a list you fill in by hand. The page shows the amount, and the new bill notification says if it is not on the bill.
- Removed the **Paid in advance** list and `sensor.meralco_bill_advance_paid` from 0.1.15.

## 0.1.15

- Follow payments in advance: add one on the page and it stays listed as waiting until Meralco shows it, as a credit balance or as credits on the next bill. You get a notification either way, also when part of it is missing from a bill.
- New sensor `sensor.meralco_bill_advance_paid`: the part no bill has used yet.

## 0.1.14

- Log the field names of two more Meralco answers, to find where payments in advance show up. No amounts are logged.

## 0.1.13

- **Consumption** has a `bills` attribute with the dates, kWh and cost of your last 24 bills, for graphs by billing period.

## 0.1.12

- Do not count the Subsidies subtotal, or an amount printed for two charges, twice.

## 0.1.11

- Read older bills better: the bill date when it is the last day of the period, and charge lines that only some months have.

## 0.1.10

- Browse your bills by month: arrows beside the month show that bill's amount, usage, rate, meter readings and charges, read from its PDF. **View PDF** opens it.
- The list of all bills is grouped by year and collapsed, so it stays short as bills add up.
- Drop the page title that Home Assistant already shows, and move **Check now** down to the sign-in card.

## 0.1.9

- Keep every bill: all PDFs are downloaded by themselves and stay after Meralco drops them from its list. They are now included in Home Assistant backups.
- Look once for bills older than Meralco's list.
- Delete a bill from its page. It is not downloaded again unless you ask for it.
- **Forget this sign-in** no longer deletes saved bills.

## 0.1.8

- List your bills on the add-on page and open them there, with zoom and a PDF download. A bill you opened before also opens while signed out.

## 0.1.7

- New option `remember_browser` (off by default): keep the sign-in browser's logins, so Google may skip its 2-step check next time. Never included in backups.
- Ask for a sign-in when Meralco answers "Invalid refresh-token", and stop saying "Signed in" on the page when the session is no longer accepted.

## 0.1.6

- Renew the sign-in before its short-lived access token runs out (about every 11 minutes) instead of every 6 hours. Meralco was revoking the session in between.
- Log whether a renewal brought a new refresh token, and Meralco's message when it brought none.

## 0.1.5

- Log Meralco's reason when it refuses to renew the sign-in, without account details.

## 0.1.4

- Track your own meter estimate: take a reading at noon on the meter reading day, then correct the last reading and the offset when the bill arrives.
- Tune the watts assumed for unmeasured devices from the last two or three bills.
- On by default (`track_meter`), and skipped if the helpers do not exist.

## 0.1.3

- Remind you once a day, at the scheduled check, while a bill is unpaid. Turn it off with `notify_unpaid`.

## 0.1.2

- Renew the sign-in every 6 hours, and retry after 30 minutes when that fails. Meralco ends it after 24 hours, so renewing once a day could be too late.
- Fix the bill date showing the start of the billing period. The current bill is read again after this update.

## 0.1.1

- Fix a page that did nothing when you pressed Sign in: it waited for a video decoder test that never finishes on some devices.
- Load the screen viewer as one file, only when it is needed, and with versioned addresses so proxies cannot serve an old copy.
- Say what is wrong when the browser's picture cannot reach your device, and write page errors to the add-on log.

## 0.1.0

- First version. Sign in to My Meralco (Google and OTP included) in a browser on the add-on's page.
- Session renewal without the browser, at least once a day.
- Bill amount, real cost, credits, kWh, rate, meter reading, dates and charges over MQTT discovery.
- Cron schedule for checks, daily by default, and a posting-delay sensor to help choose a narrower one.
