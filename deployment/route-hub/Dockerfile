ARG BASE_IMAGE=apap-route-hub:v92-191f1387
FROM ${BASE_IMAGE}
COPY next_main.py next_hub.py next_validation.py community_pack.py community_api.py community_hub.py notify_gateway.py /app/app/
COPY site/ /app/next/
CMD ["uvicorn","app.next_main:app","--host","0.0.0.0","--port","8080","--proxy-headers","--forwarded-allow-ips","*","--timeout-keep-alive","120"]
