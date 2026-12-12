#!/bin/bash
docker exec probe5-b-pg psql -U postgres -d ${DB:-bonus} -At -F' | ' -c "$1"
