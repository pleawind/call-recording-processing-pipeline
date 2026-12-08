FROM python:3.12-slim

WORKDIR /srv/crm
COPY server.py calendar.json ./

# Bookings and complaints live on a volume so they survive container restarts.
ENV PORT=8080 \
    STATE_FILE=/data/state.json \
    PYTHONUNBUFFERED=1
VOLUME ["/data"]

EXPOSE 8080
CMD ["python", "server.py"]
