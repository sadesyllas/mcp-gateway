FROM alpine:3.23
RUN apk add --no-cache openssl python3
COPY fixture.py /fixture.py
ENTRYPOINT ["python3", "/fixture.py"]
CMD ["prepare"]
