FROM python:3.11-alpine

RUN apk add --no-cache ffmpeg

WORKDIR /app
COPY ffmpeg_proxy.py /app/ffmpeg_proxy.py

EXPOSE 11495
CMD ["python3", "/app/ffmpeg_proxy.py"]
