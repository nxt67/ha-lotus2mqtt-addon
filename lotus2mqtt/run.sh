#!/usr/bin/with-contenv bashio
# Mirror the log to /config/lotus2mqtt/log.yaml (as YAML comments) so it can be read from Home Assistant.
LOGDIR=/homeassistant/lotus2mqtt
mkdir -p "$LOGDIR"
LOGFILE="$LOGDIR/log.yaml"
echo "# lotus2mqtt log, started $(date -Iseconds)" > "$LOGFILE"
exec > >(tee >(sed -u 's/^/# /' >> "$LOGFILE")) 2>&1

wait_forever() {
  bashio::log.warning "$1"
  while true; do sleep 3600; done
}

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
bashio::log.info "MQTT broker: ${MQTT_HOST}:${MQTT_PORT}"

cd /data
/app/lotus2mqtt headless-login -c "$CFG" --email "$EMAIL" --captcha "$CAPTCHA" --code "$CODE" --state /data/code_sent
rc=$?
if [ $rc -ne 0 ]; then
  wait_forever "Waiting for sign-in (exit $rc, see message above). Change the configuration and restart the add-on."
fi
bashio::log.info "Polling Lotus every ${INTERVAL}s (read-only)"
/app/lotus2mqtt run -c "$CFG" -i "$INTERVAL"
rc=$?
bashio::log.error "lotus2mqtt stopped (exit $rc); restarting in 60s"
sleep 60
exit $rc
