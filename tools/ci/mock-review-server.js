// 本地假的评审服务：只用于验证 review.ps1 的请求构造与结果解析。
// 用法：node tools/ci/mock-review-server.js [port]
// 行为：MOCK_MODE=clean 返回无问题报告；MOCK_MODE=p1 返回带 P1 的报告。
import http from 'node:http';
const port = Number(process.argv[2] || 8765);
const mode = process.env.MOCK_MODE || 'clean';
const makeReport = (withP1) => [
  '# 代码评审报告',
  '',
  '## 代码评审要求审查',
  '1. **提交行数检查**：通过',
  '',
  '## 评审日期：' + new Date(Date.now() + 8 * 3600 * 1000).toISOString().slice(0, 16).replace('T', ' '),
  '',
  '## 当前模型：mock-reviewer',
  '',
  '## 评审策略：深度评审',
  '',
  '## 预估Token统计：输入Token 0，输出Token 0，总Token 0',
  '',
  '## 修改概述：',
  '1. 状态行跟随实时进度',
  '',
  '## 问题列表：',
  '| 级别 | 文件名 | 代码片段 | 风险点/建议内容 |',
  '|------|--------|----------|----------------|',
  withP1
    ? '| P1 | MainForm.cs | 第 430 行 | 空引用可能崩溃 |'
    : '| P4 | MainForm.cs | 第 423 行 | 建议补充注释 |',
  '',
  '## 修改建议：',
  '1. 无阻塞问题',
  '',
  '## 评分结果：',
  '- **判定依据**：' + (withP1 ? '存在 P1' : '无 P1/P2'),
  '- **后续操作**：' + (withP1 ? '修复后重审' : '可合入'),
  '- **总体评分**：' + (withP1 ? '60 (需修改)' : '95 (优)'),
].join('\n');
http.createServer((req, res) => {
  let body = '';
  req.on('data', (c) => { body += c; });
  req.on('end', () => {
    res.writeHead(200, { 'Content-Type': 'application/json', 'X-Mock-Server': 'true' });
    res.end(JSON.stringify({
      choices: [{ message: { content: makeReport(mode === 'p1') } }],
      usage: { prompt_tokens: 1234, completion_tokens: 321 },
    }));
  });
}).listen(port, '127.0.0.1', () => console.log('mock review server on ' + port + ' mode=' + mode));
