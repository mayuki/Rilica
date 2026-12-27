/*
 * Lua's interpreter over programs of its own language (eng/bench/programs.sh): calls, loops of integers, a sort, strings,
 * floating point in tables, and objects that the collector has to follow. It is one function that jumps to the code of
 * each instruction by a table of addresses (`goto *`), as interpreters of many languages are.
 */
#include "bench.h"
#include "lauxlib.h"
#include "lua.h"
#include "lualib.h"

/* Each is a chunk that gives a function, which is called for a pass and gives a number */
static const struct { const char *name, *code; } paths[] = {
	{ "lua.calls",
		"local function fib(n) if n < 2 then return n end return fib(n - 1) + fib(n - 2) end\n"
		"return function() return fib(27) end" },
	{ "lua.loops",
		"return function()\n"
		"  local s = 0\n"
		"  for i = 1, 300 do for j = 1, 1000 do s = ((s * 31 + i) ~ j) & 0xffffffff end end\n"
		"  return s\n"
		"end" },
	{ "lua.sort",
		"return function()\n"
		"  local t, s, h = {}, 42, 0\n"
		"  for i = 1, 20000 do s = (s * 1103515245 + 12345) & 0x7fffffff; t[i] = s end\n"
		"  table.sort(t)\n"
		"  for i = 1, #t do h = (h * 33 + t[i]) & 0xffffffff end\n"
		"  return h\n"
		"end" },
	{ "lua.strings",
		"return function()\n"
		"  local t, n = {}, 0\n"
		"  for i = 1, 5000 do t[#t + 1] = tostring(i) .. ':' .. string.rep('x', i % 7) end\n"
		"  local s = table.concat(t, ',')\n"
		"  for w in s:gmatch('%d+:x*') do n = (n * 31 + #w) & 0xffffffff end\n"
		"  return n + #(s:gsub('x', 'yy'))\n"
		"end" },
	{ "lua.nbody",
		"local function body(x, y, z, vx, vy, vz, m) return { x = x, y = y, z = z, vx = vx, vy = vy, vz = vz, m = m } end\n"
		"return function()\n"
		"  local b = { body(0, 0, 0, 0, 0, 0, 39.5), body(4.8, -1.2, -0.1, 0.6, 2.8, 0, 0.04), body(8.3, 4.1, -0.4, -1, 1.8, 0, 0.01),\n"
		"    body(12.9, -15.1, -0.2, 1.1, 0.9, 0, 0.002), body(15.4, -25.9, 0.2, 1, 0.6, 0, 0.002) }\n"
		"  for turn = 1, 2000 do\n"
		"    for i = 1, 5 do\n"
		"      local p = b[i]\n"
		"      for j = i + 1, 5 do\n"
		"        local q = b[j]\n"
		"        local x, y, z = p.x - q.x, p.y - q.y, p.z - q.z\n"
		"        local d = x * x + y * y + z * z\n"
		"        local f = 0.001 / (d * math.sqrt(d))\n"
		"        p.vx = p.vx - x * q.m * f; p.vy = p.vy - y * q.m * f; p.vz = p.vz - z * q.m * f\n"
		"        q.vx = q.vx + x * p.m * f; q.vy = q.vy + y * p.m * f; q.vz = q.vz + z * p.m * f\n"
		"      end\n"
		"    end\n"
		"    for i = 1, 5 do local p = b[i]; p.x = p.x + 0.001 * p.vx; p.y = p.y + 0.001 * p.vy; p.z = p.z + 0.001 * p.vz end\n"
		"  end\n"
		"  return math.floor(b[1].x * 1e9)\n"
		"end" },
	{ "lua.objects",
		"local Node = {}\n"
		"Node.__index = Node\n"
		"function Node.new(value) return setmetatable({ value = value }, Node) end\n"
		"function Node:before(other) other.next = self; return other end\n"
		"return function()\n"
		"  local head, s = Node.new(0), 0\n"
		"  for i = 1, 20000 do head = head:before(Node.new(i)) end\n"
		"  while head do s = s + head.value; head = head.next end\n"
		"  return s\n"
		"end" },
};

static lua_State *state;
static int function;
static lua_Integer result;

static void call(int results)
{
	if (lua_pcall(state, 0, results, 0)) bench_fail("lua", lua_tostring(state, -1));
}

static void pass(void)
{
	lua_rawgeti(state, LUA_REGISTRYINDEX, function);
	call(1);
	result = lua_tointeger(state, -1);
	lua_pop(state, 1);
}

static uint64_t check(void) { return bench_hash(&result, sizeof result); }

int main(int argc, char **argv)
{
	static const luaL_Reg libraries[] = {
		{ LUA_GNAME, luaopen_base }, { LUA_TABLIBNAME, luaopen_table }, { LUA_STRLIBNAME, luaopen_string }, { LUA_MATHLIBNAME, luaopen_math },
	};

	bench_begin(argc, argv, 0);
	if (!(state = luaL_newstate())) bench_fail("lua", "out of memory");
	for (size_t i = 0; i < sizeof libraries / sizeof *libraries; i++) {
		luaL_requiref(state, libraries[i].name, libraries[i].func, 1);
		lua_pop(state, 1);
	}

	for (size_t i = 0; i < sizeof paths / sizeof *paths; i++) {
		if (!bench_chosen(paths[i].name)) continue;
		if (luaL_loadstring(state, paths[i].code)) bench_fail(paths[i].name, lua_tostring(state, -1));
		call(1);
		function = luaL_ref(state, LUA_REGISTRYINDEX);
		bench_path(paths[i].name, pass, check);
		luaL_unref(state, LUA_REGISTRYINDEX, function);
	}

	lua_close(state);
	return 0;
}
