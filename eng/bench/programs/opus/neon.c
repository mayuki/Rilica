/* The files of Opus that are arm_neon.h's: nothing for another processor */
#include "config.h"
#ifdef __ARM_NEON
#include "celt/arm/celt_neon_intr.c"
#include "celt/arm/pitch_neon_intr.c"
#include "silk/arm/LPC_inv_pred_gain_neon_intr.c"
#include "silk/arm/NSQ_del_dec_neon_intr.c"
#include "silk/arm/NSQ_neon.c"
#include "silk/arm/biquad_alt_neon_intr.c"
#endif
