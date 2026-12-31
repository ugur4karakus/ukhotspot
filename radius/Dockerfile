FROM freeradius/freeradius-server:3.2.8
WORKDIR /etc/freeradius
RUN rm -f sites-enabled/* mods-enabled/eap mods-enabled/ntlm_auth mods-enabled/sql
COPY radius/sql mods-enabled/sql
COPY radius/site sites-enabled/default
COPY radius/clients.conf clients.conf
COPY radius/radsec sites-available/radsec
RUN ln -s /tmp/radsec sites-enabled/radsec
COPY --chmod=755 radius/entrypoint.sh radius/healthcheck.sh /
RUN chown -R root:freerad /etc/freeradius && chmod -R g+rX,o-rwx /etc/freeradius
USER freerad
ENTRYPOINT ["/entrypoint.sh"]
