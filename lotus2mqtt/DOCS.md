# Lotus2MQTT (status + comfort)

Publishes your Lotus Eletre's status from the Lotus cloud to MQTT (`lotus/<VIN>/...`).
This build reads the car's status. It can send comfort commands only, and only while the `allow_climate` option is on: `lotus/<VIN>/cmd/climate` (`ON`, `OFF` or 16-28; runs 15 minutes), `cmd/seat_heat_driver` and `cmd/seat_heat_passenger` (0-3), `cmd/steering_wheel_heat` (`ON`/`OFF`). The raw command is removed.

Based on zivillian/lotus2mqtt (MIT) with the fixes from YvesHese/lotus2mqtt, with the raw command removed
and a sign-in that works without a terminal.

## Sign in
1. Put your Lotus account email in `email` (ideally a second account the car is shared with). Save, start.
2. Open https://zivillian.github.io/lotus2mqtt/ , solve the captcha, copy the result into `captcha`. Save, restart.
3. Lotus emails you a code. Put it in `code`. Save, restart.
4. The log says "signed in". Clear `captcha` and `code`.
