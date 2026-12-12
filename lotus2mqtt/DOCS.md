# Lotus2MQTT (status + climate)

Publishes your Lotus Eletre's status from the Lotus cloud to MQTT (`lotus/<VIN>/...`).
This build reads the car's status. The only command it can send is climate on/off (MQTT topic `lotus/<VIN>/cmd/climate`, payload `ON`, `OFF` or a temperature 16-28; runs 15 minutes), and only while the `allow_climate` option is on. Seat, steering-wheel and raw commands are removed.

Based on zivillian/lotus2mqtt (MIT) with the fixes from YvesHese/lotus2mqtt, with all remote commands except climate removed
and a sign-in that works without a terminal.

## Sign in
1. Put your Lotus account email in `email` (ideally a second account the car is shared with). Save, start.
2. Open https://zivillian.github.io/lotus2mqtt/ , solve the captcha, copy the result into `captcha`. Save, restart.
3. Lotus emails you a code. Put it in `code`. Save, restart.
4. The log says "signed in". Clear `captcha` and `code`.
