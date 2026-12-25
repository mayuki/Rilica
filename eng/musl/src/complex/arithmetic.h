/* What a compiler calls to multiply and to divide complex numbers (compiler-rt and libgcc have them, and musl leaves
 * them to those): the formulas of C11's Annex G, by which a number that is infinite in a part stays infinite.
 * REAL is the type of a part, SUFFIX that of its functions, NAME the letters of the type in the names. */
#include <math.h>

#define JOIN2(a, b, c) a##b##c
#define JOIN(a, b, c) JOIN2(a, b, c)
#define F(name) JOIN(__builtin_, name, SUFFIX)

typedef _Complex REAL number;

static inline number make(REAL x, REAL y)
{
	number z;
	__real__ z = x;
	__imag__ z = y;
	return z;
}

static inline REAL unit(REAL x)
{
	return F(copysign)(__builtin_isinf(x) ? 1 : 0, x);
}

static inline REAL no_nan(REAL x)
{
	return __builtin_isnan(x) ? F(copysign)(0, x) : x;
}

number JOIN(__mul, NAME, c3)(REAL a, REAL b, REAL c, REAL d)
{
	REAL ac = a * c, bd = b * d, ad = a * d, bc = b * c;
	REAL x = ac - bd, y = ad + bc;
	if (__builtin_isnan(x) && __builtin_isnan(y)) {
		int again = 0;
		if (__builtin_isinf(a) || __builtin_isinf(b)) {
			a = unit(a), b = unit(b), c = no_nan(c), d = no_nan(d);
			again = 1;
		}
		if (__builtin_isinf(c) || __builtin_isinf(d)) {
			c = unit(c), d = unit(d), a = no_nan(a), b = no_nan(b);
			again = 1;
		}
		if (!again && (__builtin_isinf(ac) || __builtin_isinf(bd) || __builtin_isinf(ad) || __builtin_isinf(bc))) {
			a = no_nan(a), b = no_nan(b), c = no_nan(c), d = no_nan(d);
			again = 1;
		}
		if (again) {
			x = INFINITY * (a * c - b * d);
			y = INFINITY * (a * d + b * c);
		}
	}
	return make(x, y);
}

number JOIN(__div, NAME, c3)(REAL a, REAL b, REAL c, REAL d)
{
	int scale = 0;
	REAL larger = F(fabs)(c) > F(fabs)(d) || __builtin_isnan(d) ? F(fabs)(c) : F(fabs)(d);
	if (__builtin_isfinite(larger) && larger != 0) {
		scale = JOIN(ilogb, SUFFIX, )(larger);
		c = JOIN(scalbn, SUFFIX, )(c, -scale);
		d = JOIN(scalbn, SUFFIX, )(d, -scale);
	}
	REAL square = c * c + d * d;
	REAL x = JOIN(scalbn, SUFFIX, )((a * c + b * d) / square, -scale);
	REAL y = JOIN(scalbn, SUFFIX, )((b * c - a * d) / square, -scale);
	if (__builtin_isnan(x) && __builtin_isnan(y)) {
		if (square == 0 && (!__builtin_isnan(a) || !__builtin_isnan(b))) {
			x = F(copysign)(INFINITY, c) * a;
			y = F(copysign)(INFINITY, c) * b;
		} else if ((__builtin_isinf(a) || __builtin_isinf(b)) && __builtin_isfinite(c) && __builtin_isfinite(d)) {
			a = unit(a), b = unit(b);
			x = INFINITY * (a * c + b * d);
			y = INFINITY * (b * c - a * d);
		} else if (__builtin_isinf(larger) && __builtin_isfinite(a) && __builtin_isfinite(b)) {
			c = unit(c), d = unit(d);
			x = 0 * (a * c + b * d);
			y = 0 * (b * c - a * d);
		}
	}
	return make(x, y);
}
