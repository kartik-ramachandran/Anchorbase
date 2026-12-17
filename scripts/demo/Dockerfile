FROM alpine:3.22
RUN apk add --no-cache bash curl jq postgresql17-client
COPY demo.sh /demo.sh
ENTRYPOINT ["bash", "/demo.sh"]
