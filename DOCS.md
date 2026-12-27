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
| `mqtt_topic_prefix` | `meralco_bill` | Start of the MQTT topics and entity ids |
| `notify_service` | empty | Phone to notify, for example `notify.mobile_app_my_phone` |
| `notify_new_bill` | `true` | Notify when a new bill arrives (needs `notify_service`) |
| `notify_unpaid` | `true` | Remind you once a day, at the scheduled check, while there is an amount due (needs `notify_service`) |
| `log_level` | `info` | `debug` also logs the shape of Meralco's answers, never the values |

### Choosing a schedule

Keep the daily check for a few months and watch **Bill posting delay**: the days between your meter reading and the bill showing up here. Then narrow the schedule:

| Schedule | Meaning |
|---|---|
| `0 9 * * *` | Every day at 9 AM |
| `0 8,18 12-20 * *` | 8 AM and 6 PM, from the 12th to the 20th |

Outside the schedule the add-on still renews its sign-in every 6 hours. Meralco ends a sign-in after 24 hours without a renewal, so you need to sign in again if Home Assistant was off for a day. With a narrow schedule, **Amount due** may take until the next check to drop to 0 after you pay. Unpaid reminders also follow the schedule, so keep it covering the days up to your due date. Press **Refresh** to check right away.

## Entities

All on one MQTT device, **Meralco Bill**.

| Entity | Notes |
|---|---|
| `sensor.meralco_bill_amount_due` | What you owe now; 0 once paid |
| `sensor.meralco_bill_due_date` | Timestamp, midnight at the start of the due date |
| `sensor.meralco_bill_bill_amount` | "Please pay" on the latest bill |
| `sensor.meralco_bill_electricity_cost` | Real cost before credits; every charge is an attribute |
| `sensor.meralco_bill_applied_credits` | Credits taken off the bill |
| `sensor.meralco_bill_consumption` | kWh on the latest bill |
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

## Privacy

- The session and the last values are kept in the add-on's private `/data` folder. They are included in Home Assistant backups, so treat those as private.
- The browser and its profile are deleted when the sign-in window closes.
- Account numbers, names and tokens are never logged or published over MQTT.
