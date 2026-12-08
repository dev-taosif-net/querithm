-- Phase D7 TiDB fixture bootstrap (development only; runs once, when the store is first initialized). The password is
-- the fixture's shared development one (compose.yml); it works only against this container bound to 127.0.0.1.
ALTER USER 'root'@'%' IDENTIFIED BY 'Querithm_Dev_2026!';
CREATE DATABASE IF NOT EXISTS querithm;
