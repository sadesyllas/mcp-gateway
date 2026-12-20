-- Only for the disposable cluster. Give the app ownership of one empty database.
\set generated `cat /database/writer`
CREATE ROLE gateway_a LOGIN PASSWORD :'generated';
CREATE DATABASE gateway OWNER gateway_a;
