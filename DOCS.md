# Meralco Bill

## Signing in

Open **Meralco Bill** in the sidebar and choose **Sign in**. A browser opens on the page:

1. Tap the field you want to fill in the browser.
2. Type in the box above it and press **Type**. Your text goes straight to the browser and is not stored or logged.
3. Finish the sign-in, OTP included. The window closes by itself, usually within a minute.

The window also closes after 15 minutes. If Google says the browser may not be secure, sign in to My Meralco with email and password instead, if your account has one.

When the sign-in stops working, you get a **Meralco needs login** notification and **Sign-in needed** turns on.

## Options

| Option | Default | What it does |
|---|---|---|
| `check_schedule` | `0 9 * * *` | When to check, as cron (minute hour day month weekday) in your Home Assistant time zone |
| `service_id` | empty | Your 12-digit SIN, only if you have more than one service |
| `remember_browser` | `false` | Keep the browser between sign-ins, so Google and Meralco may skip some checks. See Privacy |
| `mqtt_topic_prefix` | `meralco_bill` | Start of the MQTT topics and entity ids |
| `notify_service` | empty | Phone to notify, for example `notify.mobile_app_my_phone` |
| `notify_new_bill` | `true` | Notify when a new bill arrives (needs `notify_service`) |
| `notify_unpaid` | `true` | Remind you once a day, at the scheduled check, while there is an amount due (needs `notify_service`) |
| `notify_payment` | `true` | Notify when Meralco receives a payment (needs `notify_service`) |
| `track_meter` | `true` | Keep your own meter estimate correct (see below). Skipped if the helpers do not exist |
| `energy_entity` | `sensor.energy_total` | Your own energy total in kWh, with long-term statistics |
| `offset_entity` | `input_number.energy_offset` | Helper added to that total to match the physical meter |
| `last_reading_entity` | `input_number.last_month_reading` | Helper with the reading on the last reading day |
| `unmeasured_watts_entity` | `input_number.wattage_unaccounted` | Helper with the watts assumed for everything without a sensor |
| `unmeasured_energy_entity` | `sensor.energy_miscellaneous` | kWh sensor that adds up those watts; part of the energy total |
| `log_level` | `info` | `debug` also logs the shape of Meralco's answers, never the values |

### Choosing a schedule

Keep the daily check for a few months and watch **Bill posting delay**: the days between your meter reading and the bill showing up here. Then narrow the schedule:

| Schedule | Meaning |
|---|---|
| `0 9 * * *` | Every day at 9 AM |
| `0 8,18 12-20 * *` | 8 AM and 6 PM, from the 12th to the 20th |

Between checks the add-on renews its sign-in every few minutes, because Meralco cancels one that is left alone. If Home Assistant was off for a while, you may need to sign in again. With a narrow schedule, **Amount due** may take until the next check to drop to 0 after you pay. Unpaid reminders also follow the schedule, so keep it covering the days up to your due date. Press **Refresh** to check right away.

### Meter estimate

For homes that estimate the Meralco meter from their own sensors: energy total + offset = meter reading.

**On the meter reading day**, the add-on sets the last reading helper to your estimate at noon. It reads the value from Home Assistant's statistics, so it is still right if the add-on was off at noon. If the bill is late, it continues monthly from the last known reading day.

**When the bill arrives**, it:

1. Sets the last reading helper to Meralco's real reading.
2. Sets the offset so the estimate matches that reading. It leaves the offset alone if you changed it after the reading day, or if the change would be over 50 kWh.
3. Sets the unmeasured watts so your sensors add up to what Meralco billed, averaged over the last two or three bills. One bill alone is not enough: the hour the meter was read can shift it by several kWh. Changes under 2 W are skipped, and so are changes over 100 W, which point to a sensor problem.
4. Notifies you of what changed (needs `notify_service`).

## Entities

All on one MQTT device, **Meralco Bill**.

| Entity | Notes |
|---|---|
| `sensor.meralco_bill_amount_due` | What you owe now; 0 once paid, below 0 if Meralco shows a credit |
| `sensor.meralco_bill_last_payment` | The newest payment Meralco received |
| `sensor.meralco_bill_last_payment_date` | The day you made it |
| `sensor.meralco_bill_due_date` | Timestamp, midnight at the start of the due date |
| `sensor.meralco_bill_bill_amount` | "Please pay" on the latest bill |
| `sensor.meralco_bill_electricity_cost` | Real cost before credits; every charge is an attribute |
| `sensor.meralco_bill_applied_credits` | Credits taken off the bill |
| `sensor.meralco_bill_consumption` | kWh on the latest bill. The `bills` attribute lists up to 24 billing periods, oldest first: `start`, `end`, `kwh`, `cost` |
| `sensor.meralco_bill_rate` | PHP/kWh on the latest bill |
| `sensor.meralco_bill_meter_reading` | Meter reading on the latest bill |
| `sensor.meralco_bill_bill_date`, `_period_start`, `_period_end` | Dates |
| `sensor.meralco_bill_next_reading_date` | Timestamp; your next cutoff |
| `sensor.meralco_bill_daily_consumption`, `_daily_cost`, `_monthly_consumption` | Averages from the My Meralco dashboard |
| `sensor.meralco_bill_bill_first_seen`, `_posting_delay` | When the bill showed up, and how many days after the reading. Empty until the first new bill |
| `sensor.meralco_bill_last_update`, `_session_expires` | Diagnostics |
| `binary_sensor.meralco_bill_sign_in_needed` | On when you need to sign in again |
| `button.meralco_bill_refresh` | Check now |

## Example automations

Remind me two days before the due date, at 9 AM, if the bill is unpaid:

```yaml
triggers:
  - trigger: time
    at:
      entity_id: sensor.meralco_bill_due_date
      offset: "-39:00:00"   # midnight on the due date, minus 39 hours
conditions:
  - condition: numeric_state
    entity_id: sensor.meralco_bill_amount_due
    above: 0
actions:
  - action: notify.mobile_app_my_phone
    data:
      title: Meralco bill
      message: "₱{{ states('sensor.meralco_bill_amount_due') }} is due in two days."
```

Run something at the start of the meter reading day (your cutoff):

```yaml
triggers:
  - trigger: time
    at: sensor.meralco_bill_next_reading_date
```

## Paying in advance

The add-on reads the app's Payment History every hour, lists it on its page, and notifies you when a new payment shows up. **Paid in advance** is what you paid after the latest bill, minus what that bill asked for.

An advance payment rarely covers a whole bill. Meralco splits it into a base part and 12% VAT, and the VAT part can only pay the VAT on a bill, which is usually less than 12%. What is left over stays for a later bill, so the credits on a bill can be lower than what you paid.

## Bills

The add-on saves every bill PDF that My Meralco offers, and each new one as it arrives. Saved bills stay on the add-on page after Meralco drops them. Use the arrows beside the month, or pick one under **All bills**, to see its figures. **View PDF** opens the bill itself: tap a page to zoom, or use **Save PDF**.

The figures come from the bill PDFs. Only the amount due now and the daily and monthly averages come from Meralco's app data.

**Delete this bill** is under its last page. A deleted bill is not downloaded again by itself; while Meralco still has it, you can get it back under **Deleted**.

## Privacy

- The session and the last values are kept in the add-on's private `/data` folder. They are included in Home Assistant backups, so treat those as private.
- Saved bills are in `/data/bills`. They show your name, address and account number, and they **are** included in Home Assistant backups, because Meralco may not keep old ones. **Forget this sign-in** does not delete them.
- The browser and its profile are deleted when the sign-in window closes, unless `remember_browser` is on. Then your Google login stays in `/data/browser`, where anyone with full access to the server could use it. It is left out of backups. **Forget this sign-in**, or turning the option off, deletes it.
- Account numbers, names and tokens are never logged or published over MQTT.
