#include <stdio.h>
#include <unistd.h>
#include <stdlib.h>
#include <string.h>
typedef void *P;
extern P PQconnectdb(const char *);
extern int PQstatus(P),PQresultStatus(P);
extern int PQsendQuery(P,const char *);
extern P PQgetResult(P);
extern P PQexec(P,const char *);
extern char *PQgetvalue(P,int,int),*PQerrorMessage(P);
extern void PQclear(P),PQfinish(P);
static P connectdb(void) {
    P conn=PQconnectdb("dbname=postgres connect_timeout=3");
    if(PQstatus(conn)) { fputs(PQerrorMessage(conn),stderr); exit(1); }
    return conn;
}
static int query(P c,const char *sql,const char *expected) {
    P r=PQexec(c,sql);
    if(PQresultStatus(r)!=(expected?2:1)) {fputs(PQerrorMessage(c),stderr); exit(2);}
    int n=0;
    if(expected) {
        char *value=PQgetvalue(r,0,0);
        printf("%s -> %s\n",sql,value);
        if(*expected && strcmp(expected,value)) exit(3);
        n=atoi(value);
    } else printf("%s -> OK\n",sql);
    PQclear(r);
    return n;
}
int main(int argc, char **argv) {
    setbuf(stdout,NULL);
    P a=connectdb();
    if(argc>1 && !strcmp(argv[1],"restart")) {
        query(a,"SELECT sum(n) FROM fork_test","42");
        PQfinish(a);
        return 0;
    }
    query(a,"SELECT 40+2","42");
    int pa=query(a,"SELECT pg_backend_pid()","");
    P b=connectdb();
    int pb=query(b,"SELECT pg_backend_pid()","");
    if(pa==pb) return 4;
    query(a,"CREATE TABLE fork_test(n integer)",0);
    query(a,"BEGIN",0);
    query(a,"INSERT INTO fork_test VALUES (42)",0);
    query(b,"SELECT count(*) FROM fork_test","0");
    query(a,"COMMIT",0);
    query(b,"SELECT sum(n) FROM fork_test","42");
    query(b,"BEGIN",0);
    query(b,"INSERT INTO fork_test VALUES (3)",0);
    query(b,"ROLLBACK",0);
    query(a,"SELECT sum(n) FROM fork_test","42");
    int automatic=argc>1 && !strcmp(argv[1],"auto");
    if (automatic) {
        query(a,"SELECT count(*) FROM pg_stat_activity WHERE backend_type='autovacuum launcher'","1");
        query(a,"SELECT count(*) FROM pg_stat_activity WHERE backend_type='logical replication launcher'","1");
        query(a,"CREATE TABLE sweep(n int) WITH (autovacuum_analyze_threshold=0, autovacuum_analyze_scale_factor=0, autovacuum_vacuum_insert_threshold=0, autovacuum_vacuum_insert_scale_factor=0)",0);
        query(a,"INSERT INTO sweep SELECT generate_series(1,200) ",0);
        query(a,"SELECT pg_stat_force_next_flush()","");
        int analyzed=0;
        for(int i=0; i<24 && !analyzed; ++i) {
            usleep(500000);
            analyzed=query(a,"SELECT least(autovacuum_count,autoanalyze_count) FROM pg_stat_user_tables WHERE relname='sweep'","");
        }
        if(!analyzed) return 9;
    }
    if(automatic || (argc>1 && !strcmp(argv[1],"locks"))) {
        query(a,"BEGIN",0);
        query(a,"UPDATE fork_test SET n=n+1",0);
        query(b,"BEGIN",0);
        if(!PQsendQuery(b,"UPDATE fork_test SET n=n+1")) return 5;
        char check[160];
        snprintf(check,sizeof check,"SELECT count(*) FROM pg_locks WHERE pid=%d AND NOT granted",pb);
        int waited=0;
        for(int i=0; i<10 && !waited; i++) {
            usleep(50000);
            waited=query(a,check,"");
        }
        if(!waited) return 6;
        query(a,"ROLLBACK",0);
        P r=PQgetResult(b);
        if(PQresultStatus(r)!=1) {fputs(PQerrorMessage(b),stderr);return 7;}
        PQclear(r);
        if(PQgetResult(b)) return 8;
        query(b,"SELECT sum(n) FROM fork_test","43");
        query(b,"ROLLBACK",0);
        query(a,"SELECT sum(n) FROM fork_test","42");
    }
    PQfinish(a);
    PQfinish(b);
    return 0;
}
