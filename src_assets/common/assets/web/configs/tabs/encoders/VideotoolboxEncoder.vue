<script setup>
import { ref } from 'vue'
import Checkbox from "../../../Checkbox.vue";

const props = defineProps({
  platform: String,
  config: Object,
})

const config = ref(props.config)
</script>

<template>
  <div id="videotoolbox-encoder" class="config-page">
    <!-- Presets -->
    <div class="mb-3">
      <label for="vt_coder" class="form-label">{{ $t('config.vt_coder') }}</label>
      <select id="vt_coder" class="form-select" v-model="config.vt_coder">
        <option value="auto">{{ $t('_common.auto') }}</option>
        <option value="cabac">{{ $t('config.coder_cabac') }}</option>
        <option value="cavlc">{{ $t('config.coder_cavlc') }}</option>
      </select>
    </div>
    <Checkbox class="mb-3"
              id="vt_realtime"
              desc=""
              locale-prefix="config"
              v-model="config.vt_realtime"
              default="true"
    ></Checkbox>
    <Checkbox class="mb-3"
              id="vt_low_latency_rc"
              locale-prefix="config"
              v-model="config.vt_low_latency_rc"
              default="false"
    ></Checkbox>
    <div class="mb-3">
      <label for="vt_frames_in_flight" class="form-label">{{ $t('config.vt_frames_in_flight') }}</label>
      <input type="number" class="form-control" id="vt_frames_in_flight" placeholder="1" min="1" max="3" v-model="config.vt_frames_in_flight" />
      <div class="form-text">{{ $t('config.vt_frames_in_flight_desc') }}</div>
    </div>
  </div>
</template>
