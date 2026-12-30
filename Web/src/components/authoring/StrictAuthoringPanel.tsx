import React, { useEffect, useState } from 'react';
import { apiFetch } from '../../api/client';

type SubjectApp = 'excel' | 'word' | 'powerpoint';
type ModeKind = 'quiz' | 'practice';
type InputWay = 'form' | 'outline' | 'prompt' | 'samples';

interface StructuredError {
  code: string;
  line: number;
  field: string;
  severity: string;
  reasonVi: string;
  reasonEn: string;
  fixVi: string;
  fixEn: string;
}

interface CheckSpec {
  type: string;
  app: SubjectApp;
  label: string;
  fields: string[];
  required: string[];
  help: string;
}

function downloadTextFile(filename: string, content: string) {
  const blob = new Blob([content], { type: 'text/plain;charset=utf-8' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = filename;
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1500);
}

export function StrictAuthoringPanel({
  app,
  accentColor,
  onConfirmedDocument,
}: {
  app: SubjectApp;
  accentColor: string;
  onConfirmedDocument?: (kind: ModeKind, doc: any) => void;
}) {
  const [kind, setKind] = useState<ModeKind>('practice');
  const [way, setWay] = useState<InputWay>('form');
  const [catalog, setCatalog] = useState<CheckSpec[]>([]);
  const [samples, setSamples] = useState<any | null>(null);
  const [promptText, setPromptText] = useState('');
  const [outlineText, setOutlineText] = useState('');
  const [errors, setErrors] = useState<StructuredError[]>([]);
  const [warnings, setWarnings] = useState<StructuredError[]>([]);
  const [understanding, setUnderstanding] = useState<any | null>(null);
  const [parsedDoc, setParsedDoc] = useState<any | null>(null);
  const [msg, setMsg] = useState('');
  const [confirmed, setConfirmed] = useState(false);

  // Form builder state (Practice)
  const [examTitle, setExamTitle] = useState(`Đề thực hành ${app.toUpperCase()} mới`);
  const [selectedCheckType, setSelectedCheckType] = useState('');
  const [checkParams, setCheckParams] = useState<Record<string, string>>({});
  const [taskPrompt, setTaskPrompt] = useState('');
  const [taskPoints, setTaskPoints] = useState('1');
  const [taskHint, setTaskHint] = useState('');
  const [formTasks, setFormTasks] = useState<any[]>([]);

  // Form builder state (Quiz)
  const [qType, setQType] = useState<'mcq_single' | 'mcq_multi' | 'true_false' | 'short_text' | 'order'>('mcq_single');
  const [qPrompt, setQPrompt] = useState('');
  const [qOpts, setQOpts] = useState(['Lựa chọn A', 'Lựa chọn B', 'Lựa chọn C', 'Lựa chọn D']);
  const [qCorrect, setQCorrect] = useState('A');
  const [qShortAnswers, setQShortAnswers] = useState('');
  const [qPoints, setQPoints] = useState('1000');
  const [quizItems, setQuizItems] = useState<any[]>([]);

  // Starter / Solved pair audit state
  const [starterFile, setStarterFile] = useState<File | null>(null);
  const [solvedFile, setSolvedFile] = useState<File | null>(null);
  const [auditResult, setAuditResult] = useState<any | null>(null);

  useEffect(() => {
    apiFetch<any>('/api/authoring/catalog')
      .then((d) => {
        const list: CheckSpec[] = (d?.byApp && d.byApp[app]) || [];
        setCatalog(list);
        if (list.length > 0) setSelectedCheckType(list[0].type);
      })
      .catch(() => setCatalog([]));
    apiFetch<any>('/api/authoring/samples')
      .then((d) => setSamples(d))
      .catch(() => setSamples(null));
  }, [app]);

  useEffect(() => {
    apiFetch<any>(`/api/authoring/prompt?kind=${kind}&app=${app}`)
      .then((d) => setPromptText(d?.prompt || ''))
      .catch(() => setPromptText(''));
  }, [kind, app]);

  const activeSpec = catalog.find((c) => c.type === selectedCheckType) || null;

  const suggestPromptFromSpec = () => {
    if (!activeSpec) return;
    const parts = Object.entries(checkParams)
      .filter(([, v]) => v.trim())
      .map(([k, v]) => `${k}=${v.trim()}`);
    setTaskPrompt(`[${activeSpec.label}] ${parts.join(', ')}`);
  };

  const addPracticeTask = () => {
    if (!activeSpec) return;
    const chk: any = { type: activeSpec.type, points: Number(taskPoints) || 1 };
    for (const [k, v] of Object.entries(checkParams)) {
      if (v.trim() !== '') chk[k] = v;
    }
    const next = [
      ...formTasks,
      {
        id: `t${formTasks.length + 1}`,
        text: taskPrompt.trim() || `${activeSpec.label}`,
        hints: taskHint.trim() ? [taskHint.trim()] : [],
        checks: [chk],
      },
    ];
    setFormTasks(next);
    setTaskPrompt('');
    setTaskHint('');
    setConfirmed(false);
    setMsg(`Đã thêm câu ${next.length} (${activeSpec.type}).`);
  };

  const addQuizQuestion = () => {
    const p: any = { prompt: qPrompt.trim() };
    if (qType === 'short_text') {
      p.acceptedAnswers = qShortAnswers.split('|').map((s) => s.trim()).filter(Boolean);
    } else if (qType === 'order') {
      const items = qOpts.map((s) => s.trim()).filter(Boolean);
      p.items = items;
      p.correctOrder = items;
    } else {
      const opts = qType === 'true_false' ? ['Đúng', 'Sai'] : qOpts.map((s) => s.trim()).filter(Boolean);
      const idxs = qCorrect
        .split(/[,;\s]+/)
        .map((tok) => tok.trim().toUpperCase())
        .filter(Boolean)
        .map((tok) => (tok >= 'A' && tok <= 'F' ? tok.charCodeAt(0) - 65 : Number(tok) - 1))
        .filter((n) => !Number.isNaN(n) && n >= 0 && n < opts.length);
      p.options = opts;
      p.correctIndices = idxs;
    }
    const next = [...quizItems, { qType, points: Number(qPoints) || 1000, payload: p }];
    setQuizItems(next);
    setQPrompt('');
    setConfirmed(false);
    setMsg(`Đã thêm câu quiz ${next.length} (${qType}).`);
  };

  const runValidateForm = async () => {
    setConfirmed(false);
    const doc =
      kind === 'practice'
        ? { title: examTitle, app, projects: [{ id: 'p1', title: 'Project 1', tasks: formTasks }] }
        : { title: examTitle, mode: 'classic', questions: quizItems };
    try {
      const res = await apiFetch<any>('/api/authoring/validate-strict', {
        method: 'POST',
        body: JSON.stringify({ kind, app, title: examTitle, document: doc }),
      });
      setErrors(res.errors || []);
      setWarnings(res.warnings || []);
      setUnderstanding(res.machineUnderstanding || null);
      setParsedDoc(doc);
      setMsg(res.ok ? '✓ Kiểm tra hợp lệ! Xem mục "Máy hiểu như sau" bên dưới để xác nhận.' : `✗ Phát hiện ${(res.errors || []).length} lỗi cần sửa.`);
    } catch (e: any) {
      setMsg(e.message || 'Không thể kiểm tra đề.');
    }
  };

  const runParseOutline = async () => {
    setConfirmed(false);
    try {
      const res = await apiFetch<any>('/api/authoring/parse-outline', {
        method: 'POST',
        body: JSON.stringify({ kind, text: outlineText }),
      });
      setErrors(res.errors || []);
      setWarnings(res.warnings || []);
      setUnderstanding(res.machineUnderstanding || null);
      setParsedDoc(res.document || null);
      setMsg(res.ok ? '✓ Đọc dàn ý thành công! Xem mục "Máy hiểu như sau" để xác nhận.' : `✗ Chặn xuất bản: ${(res.errors || []).length} lỗi trong dàn ý.`);
    } catch (e: any) {
      setMsg(e.message || 'Không thể phân tích dàn ý.');
    }
  };

  const runAuditPair = async () => {
    const doc = parsedDoc || { title: examTitle, app, projects: [{ id: 'p1', title: 'Project 1', tasks: formTasks }] };
    if (!starterFile || !solvedFile) {
      setMsg('Vui lòng chọn đủ cả 2 file: file dữ liệu gốc và file đáp án.');
      return;
    }
    try {
      const fd = new FormData();
      fd.append('exam_json', JSON.stringify(doc));
      fd.append('starter_file', starterFile);
      fd.append('solved_file', solvedFile);
      const res = await apiFetch<any>('/api/authoring/audit-pair', { method: 'POST', body: fd });
      setAuditResult(res);
      setMsg(res.messageVi || '');
    } catch (e: any) {
      setMsg(e.message || 'Không thể kiểm định cặp file.');
    }
  };

  const copyPrompt = async () => {
    try {
      await navigator.clipboard.writeText(promptText);
      setMsg('Đã sao chép prompt mẫu (sinh trực tiếp từ schema & CheckSpecs.cs).');
    } catch {
      setMsg('Không truy cập được clipboard — hãy bôi đen và Ctrl+C.');
    }
  };

  return (
    <div style={{ display: 'grid', gap: 14 }}>
      <div className="card" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 10 }}>
        <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
          <button
            type="button"
            className={`btn sm ${kind === 'practice' ? 'primary' : ''}`}
            style={kind === 'practice' ? { background: accentColor, borderColor: accentColor } : undefined}
            onClick={() => { setKind('practice'); setErrors([]); setUnderstanding(null); setConfirmed(false); }}
          >
            Đề thực hành ({app.toUpperCase()})
          </button>
          <button
            type="button"
            className={`btn sm ${kind === 'quiz' ? 'primary' : ''}`}
            style={kind === 'quiz' ? { background: accentColor, borderColor: accentColor } : undefined}
            onClick={() => { setKind('quiz'); setErrors([]); setUnderstanding(null); setConfirmed(false); }}
          >
            Đề Quiz (5 loại câu)
          </button>
        </div>
        <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
          {([
            ['form', 'A. Biểu mẫu'],
            ['outline', 'B. Dàn ý văn bản'],
            ['prompt', 'C. Sao chép prompt'],
            ['samples', 'File mẫu & Dàn ý trống'],
          ] as [InputWay, string][]).map(([k, label]) => (
            <button
              key={k}
              type="button"
              className={`btn sm ${way === k ? 'primary' : 'ghost'}`}
              style={way === k ? { background: accentColor, borderColor: accentColor } : undefined}
              onClick={() => setWay(k)}
            >
              {label}
            </button>
          ))}
        </div>
      </div>

      {msg && (
        <div className="card" style={{ padding: '10px 14px', borderLeft: `4px solid ${accentColor}`, fontSize: 13.5 }}>
          {msg}
        </div>
      )}

      {/* A. Form Builder */}
      {way === 'form' && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>
            A. Tạo đề bằng biểu mẫu có cấu trúc (0 AI · không đoán ý câu văn)
          </h3>
          <label className="field-label">Tiêu đề đề</label>
          <input className="input" value={examTitle} onChange={(e) => setExamTitle(e.target.value)} style={{ width: '100%', marginBottom: 12 }} />

          {kind === 'practice' ? (
            <div style={{ display: 'grid', gap: 10 }}>
              <div style={{ display: 'grid', gridTemplateColumns: '2fr 1fr', gap: 10 }}>
                <div>
                  <label className="field-label">Loại kiểm tra (đồng bộ trực tiếp từ CheckSpecs.cs — {catalog.length} loại)</label>
                  <select
                    className="input"
                    value={selectedCheckType}
                    onChange={(e) => { setSelectedCheckType(e.target.value); setCheckParams({}); }}
                    style={{ width: '100%' }}
                  >
                    {catalog.map((c) => (
                      <option key={c.type} value={c.type}>
                        {c.type} — {c.label}
                      </option>
                    ))}
                  </select>
                </div>
                <div>
                  <label className="field-label">Điểm</label>
                  <input type="number" className="input" value={taskPoints} onChange={(e) => setTaskPoints(e.target.value)} style={{ width: '100%' }} />
                </div>
              </div>
              {activeSpec && (
                <div style={{ background: 'var(--bg-subtle, #f8fafc)', padding: 12, borderRadius: 8 }}>
                  <div className="muted" style={{ fontSize: 12.5, marginBottom: 8 }}>{activeSpec.help}</div>
                  <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(180px, 1fr))', gap: 8 }}>
                    {activeSpec.fields.map((f) => {
                      const isReq = activeSpec.required.some((r) => r.split('|').includes(f));
                      return (
                        <div key={f}>
                          <label className="field-label" style={{ fontSize: 12 }}>
                            {f}{isReq ? ' *' : ''}
                          </label>
                          <input
                            className="input"
                            value={checkParams[f] || ''}
                            onChange={(e) => setCheckParams((p) => ({ ...p, [f]: e.target.value }))}
                            style={{ width: '100%' }}
                          />
                        </div>
                      );
                    })}
                  </div>
                </div>
              )}
              <div>
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                  <label className="field-label">Câu đề hiển thị (sửa thoải mái, không làm đổi cách chấm)</label>
                  <button type="button" className="btn sm ghost" onClick={suggestPromptFromSpec}>Gợi ý câu đề</button>
                </div>
                <textarea className="input" rows={2} value={taskPrompt} onChange={(e) => setTaskPrompt(e.target.value)} style={{ width: '100%' }} />
              </div>
              <div>
                <label className="field-label">Gợi ý (Hint, tùy chọn)</label>
                <input className="input" value={taskHint} onChange={(e) => setTaskHint(e.target.value)} style={{ width: '100%' }} />
              </div>
              <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                <button type="button" className="btn" onClick={addPracticeTask}>+ Thêm câu vào đề ({formTasks.length})</button>
                <button type="button" className="btn primary" style={{ background: accentColor, borderColor: accentColor }} onClick={runValidateForm}>
                  Kiểm tra nghiêm ngặt &amp; Xem "Máy hiểu như sau"
                </button>
              </div>
            </div>
          ) : (
            <div style={{ display: 'grid', gap: 10 }}>
              <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 10 }}>
                <div>
                  <label className="field-label">Loại câu hỏi Quiz</label>
                  <select className="input" value={qType} onChange={(e) => setQType(e.target.value as any)} style={{ width: '100%' }}>
                    <option value="mcq_single">Trắc nghiệm 1 đáp án (mcq_single)</option>
                    <option value="mcq_multi">Trắc nghiệm nhiều đáp án (mcq_multi)</option>
                    <option value="true_false">Đúng / Sai (true_false)</option>
                    <option value="short_text">Điền ngắn (short_text)</option>
                    <option value="order">Sắp xếp thứ tự (order)</option>
                  </select>
                </div>
                <div>
                  <label className="field-label">Điểm</label>
                  <input type="number" className="input" value={qPoints} onChange={(e) => setQPoints(e.target.value)} style={{ width: '100%' }} />
                </div>
              </div>
              <div>
                <label className="field-label">Nội dung câu hỏi</label>
                <textarea className="input" rows={2} value={qPrompt} onChange={(e) => setQPrompt(e.target.value)} style={{ width: '100%' }} />
              </div>
              {qType === 'short_text' ? (
                <div>
                  <label className="field-label">Đáp án chấp nhận (ngăn cách bởi dấu |, giữ nguyên hoa/thường &amp; số 0 đầu)</label>
                  <input className="input" value={qShortAnswers} onChange={(e) => setQShortAnswers(e.target.value)} style={{ width: '100%' }} />
                </div>
              ) : (
                <>
                  {qType !== 'true_false' && (
                    <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                      {qOpts.map((v, i) => (
                        <input
                          key={i}
                          className="input"
                          value={v}
                          placeholder={`Lựa chọn ${String.fromCharCode(65 + i)}`}
                          onChange={(e) => setQOpts((arr) => arr.map((x, j) => (j === i ? e.target.value : x)))}
                        />
                      ))}
                    </div>
                  )}
                  {qType !== 'order' && (
                    <div>
                      <label className="field-label">Đáp án đúng (ví dụ: A hoặc A, C)</label>
                      <input className="input" value={qCorrect} onChange={(e) => setQCorrect(e.target.value)} style={{ maxWidth: 200 }} />
                    </div>
                  )}
                </>
              )}
              <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                <button type="button" className="btn" onClick={addQuizQuestion}>+ Thêm câu Quiz ({quizItems.length})</button>
                <button type="button" className="btn primary" style={{ background: accentColor, borderColor: accentColor }} onClick={runValidateForm}>
                  Kiểm tra nghiêm ngặt &amp; Xem "Máy hiểu như sau"
                </button>
              </div>
            </div>
          )}
        </div>
      )}

      {/* B. Bilingual Text Outline */}
      {way === 'outline' && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>B. Dàn ý văn bản (không cần biết JSON)</h3>
          <p className="muted" style={{ marginTop: 0, fontSize: 13 }}>
            Mỗi dòng theo dạng <code>Khóa: giá trị</code> (hỗ trợ cả tiếng Việt và tiếng Anh), khối nhiều dòng đặt trong <code>&lt;&lt;&lt; ... &gt;&gt;&gt;</code>. Không tự đoán đáp án hay bỏ qua dòng lỗi.
          </p>
          <textarea
            className="input"
            rows={14}
            value={outlineText}
            onChange={(e) => setOutlineText(e.target.value)}
            placeholder="Dán dàn ý văn bản vào đây hoặc nạp mẫu từ tab 'File mẫu & Dàn ý trống'..."
            style={{ width: '100%', fontFamily: 'Consolas, monospace', fontSize: 12.5, marginBottom: 10 }}
          />
          <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
            <button type="button" className="btn primary" style={{ background: accentColor, borderColor: accentColor }} onClick={runParseOutline}>
              Phân tích &amp; Kiểm tra nghiêm ngặt
            </button>
            {samples && (
              <button
                type="button"
                className="btn"
                onClick={() =>
                  setOutlineText(
                    kind === 'quiz'
                      ? samples.quiz?.sampleOutline || ''
                      : samples.practice?.[app]?.sampleOutline || '',
                  )
                }
              >
                Nạp dàn ý mẫu
              </button>
            )}
          </div>
        </div>
      )}

      {/* C. Copy Prompt */}
      {way === 'prompt' && (
        <div className="card">
          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 8, marginBottom: 10 }}>
            <div>
              <h3 style={{ margin: 0 }}>C. Sao chép prompt cho công cụ chatbot bên ngoài</h3>
              <p className="muted" style={{ margin: '4px 0 0', fontSize: 13 }}>
                Prompt được sinh trực tiếp từ schema &amp; <code>Core/CheckSpecs.cs</code>. Kết quả dán về mục <b>B. Dàn ý văn bản</b> vẫn qua cùng bộ kiểm tra nghiêm ngặt.
              </p>
            </div>
            <button type="button" className="btn primary" style={{ background: accentColor, borderColor: accentColor }} onClick={copyPrompt}>
              Sao chép prompt
            </button>
          </div>
          <textarea
            readOnly
            className="input"
            rows={16}
            value={promptText}
            style={{ width: '100%', fontFamily: 'Consolas, monospace', fontSize: 12.5 }}
          />
        </div>
      )}

      {/* Samples & Blank Outlines */}
      {way === 'samples' && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>Tải dàn ý mẫu, dàn ý trống &amp; prompt chuẩn</h3>
          {!samples ? (
            <p className="muted">Đang tải danh sách mẫu…</p>
          ) : (
            <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(240px, 1fr))', gap: 12 }}>
              <div style={{ border: '1px solid var(--border, #e2e8f0)', borderRadius: 8, padding: 12 }}>
                <div style={{ fontWeight: 700, marginBottom: 6 }}>Đề Quiz (đủ 5 loại câu)</div>
                <div style={{ display: 'grid', gap: 6 }}>
                  <button type="button" className="btn sm" onClick={() => downloadTextFile('quiz-sample.txt', samples.quiz.sampleOutline)}>Tải dàn ý mẫu Quiz</button>
                  <button type="button" className="btn sm" onClick={() => downloadTextFile('quiz-blank.txt', samples.quiz.blankOutline)}>Tải dàn ý trống Quiz</button>
                  <button type="button" className="btn sm" onClick={() => downloadTextFile('quiz-prompt.txt', samples.quiz.prompt)}>Tải prompt mẫu Quiz</button>
                </div>
              </div>
              {(['excel', 'word', 'powerpoint'] as SubjectApp[]).map((a) => (
                <div key={a} style={{ border: '1px solid var(--border, #e2e8f0)', borderRadius: 8, padding: 12 }}>
                  <div style={{ fontWeight: 700, marginBottom: 6 }}>Thực hành {a.toUpperCase()}</div>
                  <div style={{ display: 'grid', gap: 6 }}>
                    <button type="button" className="btn sm" onClick={() => downloadTextFile(`${a}-sample.txt`, samples.practice[a].sampleOutline)}>Tải dàn ý mẫu {a}</button>
                    <button type="button" className="btn sm" onClick={() => downloadTextFile(`${a}-blank.txt`, samples.practice[a].blankOutline)}>Tải dàn ý trống {a}</button>
                    <button type="button" className="btn sm" onClick={() => downloadTextFile(`${a}-prompt.txt`, samples.practice[a].prompt)}>Tải prompt mẫu {a}</button>
                  </div>
                </div>
              ))}
            </div>
          )}
        </div>
      )}

      {/* Structured Error Table */}
      {(errors.length > 0 || warnings.length > 0) && (
        <div className="card" style={{ borderLeft: `4px solid ${errors.length > 0 ? '#C50F1F' : '#B45309'}` }}>
          <h4 style={{ margin: '0 0 8px', color: errors.length > 0 ? '#C50F1F' : '#B45309' }}>
            {errors.length > 0 ? `Chặn xuất bản: ${errors.length} lỗi cần sửa` : `Cảnh báo: ${warnings.length}`}
          </h4>
          <div style={{ overflowX: 'auto' }}>
            <table className="tbl" style={{ width: '100%', fontSize: 12.5 }}>
              <thead>
                <tr>
                  <th>Dòng</th>
                  <th>Mã lỗi</th>
                  <th>Trường</th>
                  <th>Lý do</th>
                  <th>Cách sửa</th>
                </tr>
              </thead>
              <tbody>
                {[...errors, ...warnings].map((e, i) => (
                  <tr key={i}>
                    <td>{e.line || '—'}</td>
                    <td><code>{e.code}</code></td>
                    <td><code>{e.field}</code></td>
                    <td>{e.reasonVi}</td>
                    <td className="muted">{e.fixVi}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}

      {/* Practical Starter/Solved Pair Audit */}
      {kind === 'practice' && (
        <div className="card">
          <h4 style={{ margin: '0 0 6px' }}>Kiểm định trước khi xuất bản: File gốc (0 điểm) &amp; File đáp án (đủ điểm)</h4>
          <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 10, marginBottom: 10 }}>
            <div>
              <label className="field-label">File dữ liệu gốc</label>
              <input type="file" onChange={(e) => setStarterFile(e.target.files?.[0] || null)} />
            </div>
            <div>
              <label className="field-label">File đáp án</label>
              <input type="file" onChange={(e) => setSolvedFile(e.target.files?.[0] || null)} />
            </div>
          </div>
          <button type="button" className="btn sm" onClick={runAuditPair}>Chạy kiểm định cặp file</button>
          {auditResult && (
            <div style={{ marginTop: 8, fontSize: 13, color: auditResult.ok ? '#107C41' : '#C50F1F' }}>
              <b>{auditResult.messageVi}</b> (Gốc: {auditResult.starterScore}/{auditResult.starterMax} · Đáp án: {auditResult.solvedScore}/{auditResult.solvedMax})
            </div>
          )}
        </div>
      )}

      {/* "Máy hiểu như sau" Confirmation Screen */}
      {understanding && errors.length === 0 && (
        <div className="card" style={{ borderLeft: '4px solid #107C41' }}>
          <h3 style={{ marginTop: 0, color: '#107C41' }}>Máy hiểu như sau — Xác nhận trước khi xuất bản</h3>
          <pre style={{ background: 'var(--bg-subtle, #f8fafc)', padding: 12, borderRadius: 8, fontSize: 12.5, maxHeight: 260, overflow: 'auto' }}>
            {JSON.stringify(understanding, null, 2)}
          </pre>
          <label style={{ display: 'flex', alignItems: 'center', gap: 8, marginTop: 10, fontSize: 13.5 }}>
            <input type="checkbox" style={{ width: 'auto', flexShrink: 0 }} checked={confirmed} onChange={(e) => setConfirmed(e.target.checked)} />
            <span>Tôi đã đọc và xác nhận logic chấm trên là chính xác.</span>
          </label>
          <div style={{ marginTop: 10 }}>
            <button
              type="button"
              disabled={!confirmed}
              className="btn primary"
              style={{ background: accentColor, borderColor: accentColor }}
              onClick={() => onConfirmedDocument?.(kind, parsedDoc)}
            >
              Xác nhận &amp; Đưa vào đề thi
            </button>
          </div>
        </div>
      )}
    </div>
  );
}
