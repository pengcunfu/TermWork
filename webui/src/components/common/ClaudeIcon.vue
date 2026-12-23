<script setup lang="ts">
import { computed } from 'vue'

const props = withDefaults(defineProps<{ size?: number }>(), { size: 16 })

// Claude / Anthropic 星芒标记：12 条长短交替的射线
const rays = computed(() => {
  const cx = 12
  const cy = 12
  const inner = 0.8
  const list: { x1: number; y1: number; x2: number; y2: number }[] = []
  for (let i = 0; i < 12; i++) {
    const angle = (Math.PI * i) / 6
    const outer = i % 2 === 0 ? 9.4 : 6.8
    list.push({
      x1: +(cx + Math.cos(angle) * inner).toFixed(2),
      y1: +(cy + Math.sin(angle) * inner).toFixed(2),
      x2: +(cx + Math.cos(angle) * outer).toFixed(2),
      y2: +(cy + Math.sin(angle) * outer).toFixed(2),
    })
  }
  return list
})
</script>

<template>
  <svg
    :width="props.size"
    :height="props.size"
    viewBox="0 0 24 24"
    fill="none"
    class="agent-icon"
    aria-hidden="true"
  >
    <line
      v-for="(ray, i) in rays"
      :key="i"
      :x1="ray.x1"
      :y1="ray.y1"
      :x2="ray.x2"
      :y2="ray.y2"
      stroke="currentColor"
      stroke-width="1.9"
      stroke-linecap="round"
    />
  </svg>
</template>

<style scoped>
.agent-icon {
  display: block;
  flex-shrink: 0;
}
</style>
