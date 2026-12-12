#!/usr/bin/with-contenv bashio
set -u
OPTS=/data/options.json
CFG=/data/lotus2mqtt.yml
EMAIL=$(jq -r '.email // ""' $OPTS)
CAPTCHA=$(jq -r '.captcha // ""' $OPTS)
CODE=$(jq -r '.code // ""' $OPTS)
INTERVAL=$(jq -r '.interval // 60' $OPTS)

export MQTT_HOST=$(bashio::services mqtt "host")
export MQTT_PORT=$(bashio::services mqtt "port")
export MQTT_USER=$(bashio::services mqtt "username")
export MQTT_PASSWORD=$(bashio::services mqtt "password")

cd /data
/app/lotus2mqtt headless-login -c "$CFG" --email "$EMAIL" --captcha "$CAPTCHA" --code "$CODE" --state /data/code_sent
rc=$?
if [ $rc -ne 0 ]; then
  bashio::log.warning "Waiting for sign-in (see message above). Change the configuration and restart the add-on."
  # Stay up so the message stays visible in the log and the add-on doesn't restart-loop.
  exec sleep infinity
fi
bashio::log.info "Polling Lotus every ${INTERVAL}s (read-only)"
exec /app/lotus2mqtt run -c "$CFG" -i "$INTERVAL"
