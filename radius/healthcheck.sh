#!/bin/sh
printf 'Message-Authenticator = 0x00\n' | radclient -q -r 1 -t 3 -S /run/secrets/radius_secret 127.0.0.1:1812 status
