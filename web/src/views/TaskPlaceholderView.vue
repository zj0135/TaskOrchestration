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
  <div class="page-heading">
    <div>
      <h1>{{ title }}</h1>
      <p>从项目配置开始，准备团队的自主任务工作空间。</p>
    </div>
  </div>
  <section class="card placeholder">
    <div class="empty-symbol">▦</div>
    <h2>页面不存在</h2>
    <p class="muted">请检查访问地址是否正确，或点击下方按钮返回任务看板。</p>
    <RouterLink class="primary button-link" to="/tasks">返回任务看板</RouterLink>
  </section>
</template>
