FROM alpine:3.23
RUN apk add --no-cache python3 nftables iproute2 dnsmasq-dnssec-nftset
COPY gateway/gateway.py /gateway.py
HEALTHCHECK --interval=10s --start-period=5s --start-interval=1s CMD test -e /tmp/ready
ENTRYPOINT ["python3", "-u", "/gateway.py"]
