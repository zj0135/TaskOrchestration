<script setup lang="ts">
import { computed } from 'vue'
import { useRoute } from 'vue-router'

const route = useRoute()
const title = computed(() =>
  route.name === 'tasks'
    ? '任务看板'
    : route.name === 'task-new'
      ? '发布任务'
      : route.name === 'artifact'
        ? '任务成果'
        : route.name === 'task'
          ? '任务详情'
          : '页面不存在',
)
</script>

<template>
  <section class="page-hero">
    <div class="page-hero-copy">
      <h1 class="hero-title">{{ title }}</h1>
    </div>
  </section>
  <section v-spotlight class="card spotlight placeholder">
    <div class="empty-symbol">◈</div>
    <h2>页面不存在</h2>
    <RouterLink class="primary button-link" to="/tasks">返回任务看板</RouterLink>
  </section>
</template>
