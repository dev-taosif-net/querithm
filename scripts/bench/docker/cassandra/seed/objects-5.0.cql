-- Cassandra fixture objects that need 5.0 (Phase D8): vectors and SAI indexes. Runs after objects.cql, in its keyspace.
USE querithm;

CREATE TABLE documents (id int PRIMARY KEY, title text, category text, views int, embedding vector<float, 3>);
CREATE INDEX documents_category ON documents (category) USING 'sai';
CREATE INDEX documents_views ON documents (views) USING 'sai';
CREATE CUSTOM INDEX documents_embedding ON documents (embedding) USING 'StorageAttachedIndex' WITH OPTIONS = {'similarity_function': 'cosine'};
INSERT INTO documents (id, title, category, views, embedding) VALUES (1, 'First', 'guide', 10, [1, 2.5, -0.1]);
INSERT INTO documents (id, title, category, views, embedding) VALUES (2, 'Second', 'guide', 20, [0.9, 2.4, 0]);
INSERT INTO documents (id, title, category, views, embedding) VALUES (3, 'Third', 'news', 30, [-1, 0.5, 4]);
INSERT INTO documents (id, title, category, views) VALUES (4, 'No vector', 'news', 0);

-- Elements of a fixed size are stored without a length, all others with one (plan §10.2).
CREATE TABLE vector_types (
  id int PRIMARY KEY,
  v_int vector<int, 2>,
  v_double vector<double, 2>,
  v_uuid vector<uuid, 2>,
  v_smallint vector<smallint, 2>,
  v_text vector<text, 2>,
  v_decimal vector<decimal, 2>,
  v_list vector<frozen<list<int>>, 2>,
  v_vector vector<vector<float, 2>, 2>,
  v_udt vector<frozen<addr>, 2>,
  v_in_list list<frozen<vector<float, 2>>>
);
INSERT INTO vector_types (id, v_int, v_double, v_uuid, v_smallint, v_text, v_decimal, v_list, v_vector, v_udt, v_in_list)
VALUES (1, [1, -1], [1.5, NaN], [123e4567-e89b-42d3-a456-426614174000, 123e4567-e89b-42d3-a456-426614174001], [1, -1], ['a', 'it''s'], [1.10, 1E+3], [[1, 2], []],
  [[1, 2], [3, 4]], [{street: 'a'}, {zip: 1}], [[1, 2], [3, 4]]);
