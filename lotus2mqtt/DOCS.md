# Lotus2MQTT (status + comfort)

Publishes your Lotus Eletre's status from the Lotus cloud to MQTT (`lotus/<VIN>/...`).
This build reads the car's status. It can send comfort commands only, and only while the `allow_climate` option is on: `lotus/<VIN>/cmd/climate` (`ON` = 22 °C, `OFF` or 16-28), `cmd/seat_heat_driver` and `cmd/seat_heat_passenger` (0-3), `cmd/steering_wheel_heat` (`ON`/`OFF`); each runs 40 minutes, like the Lotus app. Charge limit: `lotus/<VIN>/cmd/charge_limit` (50-100 %), only while the `allow_charge_limit` option is on (from 0.5.0; command from Nucu1973/ha-lotus2mqtt-addon, tested on an Eletre). Charging start/stop: `lotus/<VIN>/cmd/charging` (`START`/`STOP`), only while the `allow_charging` option is on (from 0.5.1). **Tested on a Lotus Eletre on 16 Dec 2026: charge limit, charging start and charging stop all work.** The raw command is removed. Nothing is sent unless the car is parked with the engine off (the answer then has code `in_use`). Commands go one at a time, 15 s apart; the status is published again 20, 50 and 90 s after a command, and a command a sleeping car missed is sent once more. Whether the car acted shows in `additionalVehicleStatus/climateStatus`: `preClimateActive`, `drvHeatSts`/`passHeatingSts` (0 off to 3) and `steerWhlHeatingSts` (1 on, 2 off). Command code from the YvesHese/lotus2mqtt fork (12 Dec 2026).

Based on zivillian/lotus2mqtt (MIT) with the fixes from YvesHese/lotus2mqtt, with the raw command removed
and a sign-in that works without a terminal.

## Sign in
1. Put your Lotus account email in `email` (ideally a second account the car is shared with). Save, start.
2. Open https://zivillian.github.io/lotus2mqtt/ , solve the captcha, copy the result into `captcha`. Save, restart.
3. Lotus emails you a code. Put it in `code`. Save, restart.
4. The log says "signed in". Clear `captcha` and `code`.
