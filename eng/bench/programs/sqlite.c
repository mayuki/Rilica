/*
 * SQLite on a database in memory (eng/bench/programs.sh): rows inserted, an index built, rows looked up by their
 * key and by an index, a table read through with a condition, groups and an order, a join, and rows changed and
 * deleted. The database is a table of 100,000 rows that the driver makes of its own numbers, so the input is not
 * read, and no file is touched.
 */
#include "bench.h"
#include "sqlite3.h"

#define ROWS 100000

static sqlite3 *database;
static uint64_t made, seed;

static void sql_fail(const char *what)
{
	bench_fail(what, sqlite3_errmsg(database));
}

static void run(const char *sql)
{
	if (sqlite3_exec(database, sql, 0, 0, 0) != SQLITE_OK) sql_fail(sql);
}

static sqlite3_stmt *prepare(const char *sql)
{
	sqlite3_stmt *statement;
	if (sqlite3_prepare_v2(database, sql, -1, &statement, 0) != SQLITE_OK) sql_fail(sql);
	return statement;
}

/* xorshift64*: the same numbers everywhere */
static uint64_t next(void)
{
	seed ^= seed >> 12;
	seed ^= seed << 25;
	seed ^= seed >> 27;
	return seed * 2685821657736338717u;
}

/* What a statement gives, row by row, into the number of what the pass made */
static void take(sqlite3_stmt *statement)
{
	int result, columns = sqlite3_column_count(statement);
	while ((result = sqlite3_step(statement)) == SQLITE_ROW) {
		for (int i = 0; i < columns; i++) {
			if (sqlite3_column_type(statement, i) == SQLITE_TEXT) {
				made = made * 31 + bench_hash(sqlite3_column_text(statement, i), (size_t)sqlite3_column_bytes(statement, i));
			} else if (sqlite3_column_type(statement, i) == SQLITE_FLOAT) {
				double value = sqlite3_column_double(statement, i);
				made = made * 31 + bench_hash(&value, sizeof value);
			} else {
				made = made * 31 + (uint64_t)sqlite3_column_int64(statement, i);
			}
		}
	}
	if (result != SQLITE_DONE) sql_fail("step");
	sqlite3_reset(statement);
}

static void query(const char *sql)
{
	sqlite3_stmt *statement = prepare(sql);
	take(statement);
	sqlite3_finalize(statement);
}

/* A table of ROWS rows: a number below ROWS, a word of a few syllables, and an amount with two decimals */
static void fill(const char *table)
{
	static const char *const syllables[] = {
		"ka", "ri", "to", "me", "shi", "no", "ha", "ru", "an", "el", "or", "ys", "ven", "dal", "qu", "ix",
	};
	char sql[128], word[64];
	sqlite3_stmt *insert;
	snprintf(sql, sizeof sql, "CREATE TABLE %s(id INTEGER PRIMARY KEY, number INTEGER, word TEXT, amount REAL)", table);
	run(sql);
	snprintf(sql, sizeof sql, "INSERT INTO %s VALUES(?1, ?2, ?3, ?4)", table);
	insert = prepare(sql);

	seed = 88172645463325252u;
	for (int id = 1; id <= ROWS; id++) {
		uint64_t random = next();
		int length = 0;
		for (int n = 2 + (int)(random >> 60) % 4; n > 0; n--, random >>= 4)
			length += snprintf(word + length, sizeof word - (size_t)length, "%s", syllables[random & 15]);

		sqlite3_bind_int(insert, 1, id);
		sqlite3_bind_int64(insert, 2, (sqlite3_int64)(next() % ROWS));
		sqlite3_bind_text(insert, 3, word, length, SQLITE_TRANSIENT);
		sqlite3_bind_double(insert, 4, (double)(next() % 1000000) / 100);
		if (sqlite3_step(insert) != SQLITE_DONE) sql_fail("insert");
		sqlite3_reset(insert);
	}
	sqlite3_finalize(insert);
}

static void insert_pass(void)
{
	run("BEGIN");
	fill("fresh");
	made = 0;
	query("SELECT count(*), sum(number), min(word), max(word), total(amount) FROM fresh");
	run("DROP TABLE fresh");
	run("COMMIT");
}

static void index_pass(void)
{
	run("CREATE INDEX item_word ON item(word, amount)");
	made = 0;
	query("SELECT word, amount FROM item INDEXED BY item_word ORDER BY word, amount LIMIT 3 OFFSET 777");
	run("DROP INDEX item_word");
}

static void lookup_pass(void)
{
	sqlite3_stmt *by_key = prepare("SELECT number, word FROM item WHERE id = ?1");
	sqlite3_stmt *by_index = prepare("SELECT count(*), max(amount) FROM item WHERE number = ?1");
	seed = 2463534242u;
	made = 0;
	for (int i = 0; i < ROWS; i++) {
		sqlite3_bind_int64(by_key, 1, (sqlite3_int64)(next() % ROWS) + 1);
		take(by_key);
		sqlite3_bind_int64(by_index, 1, (sqlite3_int64)(next() % ROWS));
		take(by_index);
	}
	sqlite3_finalize(by_key);
	sqlite3_finalize(by_index);
}

static void scan_pass(void)
{
	made = 0;
	query("SELECT count(*), sum(number), max(length(word)), total(amount) FROM item "
		"WHERE word LIKE '%ri%' AND number % 7 < 5 AND amount BETWEEN 100 AND 9000");
	query("SELECT count(*), sum(length(word) * (number & 255)) FROM item WHERE substr(word, 2, 3) > 'f' OR amount < 50");
}

static void group_pass(void)
{
	made = 0;
	query("SELECT number % 1000 AS k, count(*) AS n, total(amount) FROM item GROUP BY k ORDER BY n DESC, k LIMIT 10");
	query("SELECT word, count(*), min(number) FROM item GROUP BY word ORDER BY 2 DESC, 1 LIMIT 10");
	query("SELECT id, word FROM item ORDER BY word DESC, amount LIMIT 5 OFFSET 50000");
}

static void join_pass(void)
{
	made = 0;
	query("SELECT count(*), sum(b.number), max(b.word) FROM item a JOIN item b ON b.id = a.number WHERE a.amount < 6000");
	query("SELECT count(*) FROM item a JOIN item b ON b.number = a.number WHERE a.id <= 20000 AND b.amount > a.amount");
}

static void change_pass(void)
{
	run("BEGIN");
	run("UPDATE item SET amount = amount + 1, word = word || 'x' WHERE id % 3 = 0");
	run("UPDATE item SET number = (number * 7 + 1) % 100000 WHERE id % 4 = 1");
	run("DELETE FROM item WHERE number % 5 = 0");
	made = 0;
	query("SELECT count(*), sum(number), total(amount), sum(length(word)) FROM item");

	/* The rows are as they were for the next pass */
	run("ROLLBACK");
}

static uint64_t check(void) { return made; }

int main(int argc, char **argv)
{
	/* The paths that read the table `item` and leave it as it was */
	static const struct { const char *name; void (*pass)(void); } paths[] = {
		{ "sqlite.index", index_pass }, { "sqlite.lookup", lookup_pass }, { "sqlite.scan", scan_pass },
		{ "sqlite.group", group_pass }, { "sqlite.join", join_pass }, { "sqlite.change", change_pass },
	};
	const int count = sizeof paths / sizeof paths[0];
	int any = 0;

	bench_begin(argc, argv, 0);
	if (sqlite3_open(":memory:", &database) != SQLITE_OK) sql_fail("open");

	bench_path("sqlite.insert", insert_pass, check);

	/* The table, with the index that rows are looked up and joined by: made if a path is run that reads it */
	for (int i = 0; i < count; i++) any |= bench_chosen(paths[i].name);
	if (any) {
		run("BEGIN");
		fill("item");
		run("CREATE INDEX item_number ON item(number)");
		run("COMMIT");
	}
	for (int i = 0; i < count; i++) bench_path(paths[i].name, paths[i].pass, check);

	sqlite3_close(database);
	return 0;
}
