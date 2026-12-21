#!/bin/sh
# Makes a development certificate authority and one server certificate for the names the single-machine setup uses, unless a
# certificate that is valid for at least another day is already there. For development only: the private keys are readable by
# every container that mounts the volume, and the authority's key is deleted once it has signed, so it can sign nothing else.
set -eu
cd /certs
if [ -f server.crt ] && openssl x509 -checkend 86400 -noout -in server.crt >/dev/null 2>&1; then
  echo "certs: the existing development certificate is kept"
  exit 0
fi
rm -f ./*
openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj "/CN=Agent OS development CA" \
  -addext "basicConstraints=critical,CA:TRUE" -addext "keyUsage=critical,keyCertSign" \
  -keyout ca.key -out ca.crt 2>/dev/null
openssl req -newkey rsa:2048 -nodes -subj "/CN=agentos-dev" -keyout server.key -out server.csr 2>/dev/null
printf 'subjectAltName=DNS:api,DNS:idp,DNS:localhost,IP:127.0.0.1\nextendedKeyUsage=serverAuth\nbasicConstraints=CA:FALSE\n' > server.ext
openssl x509 -req -in server.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 30 -extfile server.ext -out server.crt 2>/dev/null
# The identity provider is a Java program and reads a PKCS#12 keystore.
openssl pkcs12 -export -in server.crt -inkey server.key -out server.p12 -passout pass:dev-only
# What the server trusts: the usual public authorities and this development one.
cat /etc/ssl/certs/ca-certificates.crt ca.crt > trust.crt
rm -f ca.key ca.srl server.csr server.ext
chmod 644 ./*
echo "certs: made a development certificate for api, idp and localhost, valid for 30 days"
