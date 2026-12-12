# Lotus2MQTT (read-only)

Publishes your Lotus Eletre's status from the Lotus cloud to MQTT (`lotus/<VIN>/...`).
This build never sends commands to the car.

Based on zivillian/lotus2mqtt (MIT) with the fixes from YvesHese/lotus2mqtt, with remote commands removed
and a sign-in that works without a terminal.

## Sign in
1. Put your Lotus account email in `email` (ideally a second account the car is shared with). Save, start.
2. Open https://zivillian.github.io/lotus2mqtt/ , solve the captcha, copy the result into `captcha`. Save, restart.
3. Lotus emails you a code. Put it in `code`. Save, restart.
4. The log says "signed in". Clear `captcha` and `code`.
