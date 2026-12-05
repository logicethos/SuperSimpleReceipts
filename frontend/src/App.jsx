import React, { useState, useEffect, useRef } from 'react';
import axios from 'axios';
import { Worker, Viewer } from '@react-pdf-viewer/core';
import { defaultLayoutPlugin } from '@react-pdf-viewer/default-layout';
import '@react-pdf-viewer/core/lib/styles/index.css';
import '@react-pdf-viewer/default-layout/lib/styles/index.css';
import appLogo from './assets/logo.png';
import { 
  Upload, Mail, CheckCircle, AlertCircle, Loader2, 
  FileText, Calendar, Hash, Tag, Info, User, ChevronRight,
  ShieldCheck, ArrowRight, Zap, Globe, Settings as SettingsIcon,
  X, Save, RotateCcw, Clock, Coins, UserPlus, Phone, Link as LinkIcon,
  Trash2, ChevronDown, Plus
} from 'lucide-react';

const API_BASE = '/api/receipts';
axios.defaults.timeout = 60000; // 60 seconds for AI tasks

function valuesDiffer(left, right) {
  return String(left ?? '') !== String(right ?? '');
}

function keepEdited(previous, baseline, next) {
  return valuesDiffer(previous, baseline) ? previous : next;
}

// 1 and 0 are not a printed foreign-per-£1 rate. The old extractor used 1.0 when the invoice was silent.
function statedExchangeRate(value) {
  if (value === undefined || value === null || value === '') return '';
  const number = Number(value);
  if (!Number.isFinite(number) || number <= 0 || number === 1) return '';
  return String(value);
}

// The inbox poll rebuilds this object every few seconds. Keep the previous
// state when the extraction itself has not changed, so the open form is not reset.
function mergeCachedExtractions(prev, cached) {
  let changed = false;
  const next = { ...prev };
  for (const [id, data] of Object.entries(cached)) {
    if (JSON.stringify(prev[id]) !== JSON.stringify(data)) {
      next[id] = data;
      changed = true;
    }
  }
  return changed ? next : prev;
}

// Learned supplier and VAT mappings still replace untouched fields.
// Amounts, date, reference, and description the reviewer changed stay put.
function applyEditsOverServer(prev, baseline, data) {
  if (!prev || !baseline || prev.inbox_id !== data.inbox_id || baseline.inbox_id !== data.inbox_id) {
    return data;
  }

  const baseLine = baseline.line_items?.[0] || {};
  const prevLine = prev.line_items?.[0] || {};
  const nextLine = { ...(data.line_items?.[0] || {}) };
  nextLine.unit_net = keepEdited(prevLine.unit_net, baseLine.unit_net, nextLine.unit_net);
  nextLine.description = keepEdited(prevLine.description, baseLine.description, nextLine.description);
  nextLine.nominal_code_id = keepEdited(prevLine.nominal_code_id, baseLine.nominal_code_id, nextLine.nominal_code_id);
  nextLine.vat_rate_id = keepEdited(prevLine.vat_rate_id, baseLine.vat_rate_id, nextLine.vat_rate_id);

  return {
    ...data,
    date: keepEdited(prev.date, baseline.date, data.date),
    reference: keepEdited(prev.reference, baseline.reference, data.reference),
    currency_code: keepEdited(prev.currency_code, baseline.currency_code, data.currency_code),
    exchange_rate: keepEdited(prev.exchange_rate, baseline.exchange_rate, data.exchange_rate),
    supplier_id: keepEdited(prev.supplier_id, baseline.supplier_id, data.supplier_id),
    vat_total: keepEdited(prev.vat_total, baseline.vat_total, data.vat_total),
    total: keepEdited(prev.total, baseline.total, data.total),
    net_total: keepEdited(prev.net_total, baseline.net_total, data.net_total),
    line_items: data.line_items?.length
      ? [nextLine, ...data.line_items.slice(1)]
      : prev.line_items,
  };
}

function App() {
  const [emails, setEmails] = useState([]);
  const [metadata, setMetadata] = useState({ suppliers: [], nominals: [], vat_rates: [], currencies: [] });
  const [currentInvoice, setCurrentInvoice] = useState(null);
  const [formData, setFormData] = useState(null);
  const [loading, setLoading] = useState(false);
  const [status, setStatus] = useState(null); // { type, message }
  const [isFading, setIsFading] = useState(false);

  useEffect(() => {
    if (status) {
      setIsFading(false);
      // Keep errors on screen until dismissed; auto-hide successes.
      if (status.type !== 'error') {
        const fadeTimer = setTimeout(() => {
          setIsFading(true);
        }, 2700);

        const removeTimer = setTimeout(() => {
          setStatus(null);
          setIsFading(false);
        }, 3000);

        return () => {
          clearTimeout(fadeTimer);
          clearTimeout(removeTimer);
        };
      }
    }
  }, [status]);
  const [showSettings, setShowSettings] = useState(false);
  const [showPrompts, setShowPrompts] = useState(false);
  const [showLog, setShowLog] = useState(false);
  const [showMenu, setShowMenu] = useState(false);
  const [logData, setLogData] = useState([]);
  const [expandedLogHash, setExpandedLogHash] = useState(null);
  const [copied, setCopied] = useState(false);
  
  // New Supplier Dialog State
  const [showSupplierModal, setShowSupplierModal] = useState(false);
  const [supplierModalError, setSupplierModalError] = useState(null);
  const [newSupplierData, setNewSupplierModalData] = useState({ 
    name: '', code: '', vat: '', email: '', address: '',
    website: '', telephone: '', postcode: '', currency_id: 0, nominal_id: 5000
  });

  const [prompts, setPrompts] = useState([]);
  const [aiModels, setAiModels] = useState([]);
  const [showAddModel, setShowAddModel] = useState(false);
  const [editingModel, setEditingModel] = useState(null);
  const [selectedModelForReprocess, setSelectedModelForReprocess] = useState(0);

  // Background processing state & Queue
  const [extractionResults, setExtractionResults] = useState({}); // id -> data
  const [processingIds, setProcessingIds] = useState(new Set());
  const processingRef = useRef(new Set());
  const queueRef = useRef([]);
  const activeCountRef = useRef(0);
  const fileInputRef = useRef(null);
  const formServerBaseline = useRef(null);

  const [gdriveConnected, setGdriveConnected] = useState(false);
  const [gdriveNeedsConfig, setGdriveNeedsConfig] = useState(false);
  const [gdriveConfig, setGdriveConfig] = useState({ client_id: '', client_secret: '' });

  const defaultLayoutPluginInstance = defaultLayoutPlugin();

  useEffect(() => {
    fetchMetadata();
    fetchInbox(); 
    fetchPrompts();
    fetchAiModels();
    fetchGDriveStatus();

    const inboxPoll = setInterval(() => { fetchInbox(); }, 4000);

    // Handle Google Drive connection callback
    const urlParams = new URLSearchParams(window.location.search);
    if (urlParams.get('google_drive') === 'connected') {
      setStatus({ type: 'success', message: 'Google Drive connected successfully!' });
      window.history.replaceState({}, document.title, window.location.pathname);
    }

    return () => clearInterval(inboxPoll);
  }, []);

  const fetchGDriveStatus = async () => {
    try {
      const res = await axios.get('/api/google-drive/status');
      setGdriveConnected(res.data.is_connected);
      setGdriveNeedsConfig(res.data.needs_config);
      if (res.data.client_id) {
        setGdriveConfig(prev => ({ ...prev, client_id: res.data.client_id }));
      }
      if (res.data.token_invalid) {
        setStatus({ type: 'error', message: 'Google Drive login expired. Opening Google sign-in…' });
        setGdriveConnected(false);
        await connectGDrive();
      }
    } catch (err) {
      console.error("Failed to fetch GDrive status", err);
    }
  };

  const saveGDriveConfig = async () => {
    try {
      await axios.post('/api/google-drive/config', gdriveConfig);
      setGdriveNeedsConfig(false);
      setStatus({ type: 'success', message: 'Google credentials saved. You can now connect.' });
    } catch (err) {
      setStatus({ type: 'error', message: 'Failed to save Google credentials.' });
    }
  };

  const connectGDrive = async () => {
    try {
      const res = await axios.get('/api/google-drive/authorize');
      window.location.href = res.data.url;
    } catch (err) {
      const msg = err.response?.data || 'Failed to start Google Drive authorization.';
      setStatus({ type: 'error', message: msg });
    }
  };

  const disconnectGDrive = async () => {
    if (!window.confirm("Disconnect Google Drive? PDFs will no longer be stored there.")) return;
    try {
      await axios.delete('/api/google-drive/disconnect');
      setGdriveConnected(false);
      fetchGDriveStatus();
      setStatus({ type: 'success', message: 'Google Drive disconnected.' });
    } catch (err) {
      setStatus({ type: 'error', message: 'Failed to disconnect Google Drive.' });
    }
  };

  const fetchAiModels = async () => {
    try {
      const res = await axios.get(`${API_BASE}/models`);
      setAiModels(res.data);
    } catch (err) {
      console.error("Failed to fetch AI models", err);
    }
  };

  const saveAiModel = async (model) => {
    try {
      await axios.post(`${API_BASE}/models`, model);
      fetchAiModels();
      setShowAddModel(false);
      setEditingModel(null);
      setStatus({ type: 'success', message: 'AI Model configuration saved.' });
    } catch (err) {
      setStatus({ type: 'error', message: 'Failed to save AI model.' });
    }
  };

  const deleteAiModel = async (id) => {
    if (!window.confirm("Delete this model configuration?")) return;
    try {
      await axios.delete(`${API_BASE}/models/${id}`);
      fetchAiModels();
    } catch (err) {
      setStatus({ type: 'error', message: 'Failed to delete model.' });
    }
  };

  const handleCalc = (targetField) => {
    if (!formData) return;
    const net = parseFloat(formData?.line_items?.[0]?.unit_net) || 0;
    const vat = parseFloat(formData?.vat_total) || 0;
    const total = parseFloat(formData?.total) || 0;
    const selectedVatId = formData?.line_items?.[0]?.vat_rate_id || 1;
    const vatRate = metadata.vat_rates.find(v => v.id === selectedVatId)?.rate || 0;

    const newFormData = { ...formData, line_items: [...formData.line_items] };
    newFormData.line_items[0] = { ...newFormData.line_items[0] };

    if (targetField === 'vat') {
      const calculatedVat = (net * (vatRate / 100)).toFixed(2);
      newFormData.vat_total = calculatedVat;
      newFormData.total = (net + parseFloat(calculatedVat)).toFixed(2);
    } else if (targetField === 'net') {
      const calculatedNet = (total / (1 + (vatRate / 100))).toFixed(2);
      newFormData.line_items[0].unit_net = calculatedNet;
      newFormData.vat_total = (total - parseFloat(calculatedNet)).toFixed(2);
    } else if (targetField === 'total') {
      newFormData.total = (net + vat).toFixed(2);
    }

    setFormData(newFormData);
  };

  // ... (rest of helper functions)


  // Fetch prompts when opening settings if they are empty
  useEffect(() => {
    if (showSettings && prompts.length === 0) {
      fetchPrompts();
    }
  }, [showSettings]);

  const fuzzyMatchSupplier = (extractedName) => {
    if (!extractedName || metadata.suppliers.length === 0) return null;
    const name = extractedName.toLowerCase().trim();
    
    // 1. Direct Case-Insensitive Match
    let match = metadata.suppliers.find(s => s.name.toLowerCase().trim() === name);
    if (match) return match;

    // 2. Normalize and check Substrings (more aggressive)
    const normalize = (str) => str.toLowerCase()
      .replace(/\b(services|ltd|limited|plc|uk|group|llp|accounting|accountancy|solutions|intl|international)\b/gi, '')
      .replace(/\s+/g, ' ')
      .trim();
      
    const normalizedExtracted = normalize(name);
    if (!normalizedExtracted) return null;
    
    match = metadata.suppliers.find(s => {
      const normalizedS = normalize(s.name);
      return normalizedS === normalizedExtracted || normalizedS.includes(normalizedExtracted) || normalizedExtracted.includes(normalizedS);
    });

    return match;
  };

  // Watch for when currentInvoice changes - DYNAMIC LEARNING logic
  useEffect(() => {
    const applyDynamicMetadata = async () => {
      console.log("Current Invoice ID:", currentInvoice?.id);
      if (currentInvoice) {
        const rawData = extractionResults[currentInvoice.id];
        
        if (rawData?.is_duplicate) {
           // SILENT AUTO-DELETE for duplicates when selected
           setEmails(prev => prev.filter(e => e.id !== currentInvoice.id));
           setCurrentInvoice(null);
           const newResults = { ...extractionResults };
           delete newResults[currentInvoice.id];
           setExtractionResults(newResults);
           return;
        }

        if (rawData && !rawData.error) {
          // Deep copy to avoid mutating the cached raw result
          const data = JSON.parse(JSON.stringify(rawData));
          console.log("Found raw result for ID:", currentInvoice.id, "Applying dynamic metadata...");

          // DYNAMIC METADATA CHECK: Fetch latest supplier match and defaults from DB
          if (data.supplier_name) {
            try {
              const matchRes = await axios.get(`${API_BASE}/match-supplier?name=${encodeURIComponent(data.supplier_name)}`);
              if (matchRes.data.matched) {
                data.supplier_id = matchRes.data.supplier_id;
                if (data.line_items?.[0]) {
                  data.line_items[0].nominal_code_id = matchRes.data.nominal_code_id;
                  data.learned_description = matchRes.data.learned_description;
                  // If AI gave a generic description, prefer the learned one
                  if (!data.line_items[0].description || data.line_items[0].description === 'Total Amount') {
                     data.line_items[0].description = matchRes.data.learned_description;
                  }
                }
              }
            } catch (mErr) {
              console.error("Dynamic mapping failed", mErr);
            }
          }

          // MAGIC VAT MATCHING: If rate is default but numbers match a specific rate, auto-select it
          if (metadata.vat_rates.length > 0 && data.line_items?.[0]) {
            const net = parseFloat(data.line_items[0].unit_net) || 0;
            const vat = parseFloat(data.vat_total) || 0;
            
            if (net > 0) {
              const currentRate = metadata.vat_rates.find(v => v.id === data.line_items[0].vat_rate_id)?.rate || 0;
              const expectedVatAtCurrent = Math.round(net * (currentRate / 100) * 100) / 100;
              
              if (Math.abs(expectedVatAtCurrent - vat) > 0.011) {
                const matchingRate = metadata.vat_rates.find(v => {
                  const expected = Math.round(net * (v.rate / 100) * 100) / 100;
                  return Math.abs(expected - vat) <= 0.011;
                });
                if (matchingRate) {
                  data.line_items[0].vat_rate_id = matchingRate.id;
                }
              }
            } else if (net === 0 && vat === 0) {
               // If both are 0, default to the 0% rate if it exists
               const zeroRate = metadata.vat_rates.find(v => v.rate === 0);
               if (zeroRate) {
                  data.line_items[0].vat_rate_id = zeroRate.id;
               }
            }
          }

          // MAGIC CURRENCY MATCHING: Ensure the extracted currency code is reflected in the UI state
          if (data.currency_code && metadata.currencies.length > 0) {
            const matched = metadata.currencies.find(c => c.code.toUpperCase() === data.currency_code.toUpperCase());
            if (matched) {
               data.currency_code = matched.code;
            }
          }

          if (!data.inbox_id) data.inbox_id = currentInvoice.id;
          setFormData(prev => {
            const merged = applyEditsOverServer(prev, formServerBaseline.current, data);
            formServerBaseline.current = data;
            return merged;
          });
        } else {
          formServerBaseline.current = null;
          setFormData(null);
        }
      } else {
        formServerBaseline.current = null;
        setFormData(null);
      }
    };

    applyDynamicMetadata();
  }, [currentInvoice, extractionResults, metadata.vat_rates, metadata.suppliers, metadata.currencies]);

  // Failsafe: If currentInvoice is selected but no result exists, add to queue
  useEffect(() => {
    if (currentInvoice && !extractionResults[currentInvoice.id] && !processingRef.current.has(currentInvoice.id)) {
      addToExtractionQueue(currentInvoice);
    }
  }, [currentInvoice, extractionResults]);

  const handleCopyEmail = () => {
    const email = "receipts@supersimple.ai";
    
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(email).then(() => {
        setCopied(true);
        setTimeout(() => setCopied(false), 2000);
      }).catch(err => {
        console.error('Failed to copy via navigator: ', err);
        fallbackCopyTextToClipboard(email);
      });
    } else {
      fallbackCopyTextToClipboard(email);
    }
  };

  const fallbackCopyTextToClipboard = (text) => {
    const textArea = document.createElement("textarea");
    textArea.value = text;
    
    // Ensure the textarea is not visible
    textArea.style.top = "0";
    textArea.style.left = "0";
    textArea.style.position = "fixed";
    textArea.style.opacity = "0";
    
    document.body.appendChild(textArea);
    textArea.focus();
    textArea.select();

    try {
      const successful = document.execCommand('copy');
      if (successful) {
        setCopied(true);
        setTimeout(() => setCopied(false), 2000);
      }
    } catch (err) {
      console.error('Fallback copy failed', err);
    }

    document.body.removeChild(textArea);
  };

  const formatExtractedData = (data) => {
    if (!data) return data;
    // Deep copy to avoid mutating cache
    const formatted = {
      ...data,
      line_items: data.line_items ? data.line_items.map(li => ({ ...li })) : []
    };

    formatted.exchange_rate = statedExchangeRate(formatted.exchange_rate);

    // Format top-level fields
    const fields = ['vat_total', 'total', 'net_total'];
    fields.forEach(f => {
      if (formatted[f] !== undefined && formatted[f] !== null) {
        formatted[f] = Number(formatted[f]).toFixed(2);
      }
    });

    // Format line item fields
    if (formatted.line_items?.[0]) {
      const f = 'unit_net';
      if (formatted.line_items[0][f] !== undefined && formatted.line_items[0][f] !== null) {
        formatted.line_items[0][f] = Number(formatted.line_items[0][f]).toFixed(2);
      }
    }
    return formatted;
  };

  const syncSelectedInstructions = (items) => {
    setCurrentInvoice(prev => {
      if (!prev) return prev;
      const fresh = items.find(item => item.id === prev.id);
      if (!fresh || (fresh.instructions ?? null) === (prev.instructions ?? null)) return prev;
      return { ...prev, instructions: fresh.instructions ?? null };
    });
  };

  const fetchMetadata = async () => {
    try {
      const res = await axios.get(`${API_BASE}/metadata`);
      setMetadata(res.data);
    } catch (err) {
      console.error("Failed to fetch metadata", err);
    }
  };

  const fetchInbox = async () => {
    try {
      const res = await axios.get(`${API_BASE}/inbox`);
      setEmails(res.data);
      syncSelectedInstructions(res.data);
      
      const cachedResults = {};
      res.data.forEach(item => {
        if (item.extracted_data) {
           // Backend already flattened the extracted_data
           cachedResults[item.id] = {
              ...formatExtractedData(item.extracted_data),
              inbox_id: item.id
           };
        }
      });
      setExtractionResults(prev => mergeCachedExtractions(prev, cachedResults));
      
      res.data.forEach(invoice => {
        if (!cachedResults[invoice.id]) {
           addToExtractionQueue(invoice, 0, false);
        }
      });
    } catch (err) {
      console.error("Failed to fetch inbox", err);
    }
  };

  const fetchEmails = async () => {
    setLoading(true);
    try {
      const res = await axios.get(`${API_BASE}/fetch-emails`);
      // Sync also returns the updated inbox list
      setEmails(res.data);
      syncSelectedInstructions(res.data);
      
      const cachedResults = {};
      res.data.forEach(item => {
        if (item.extracted_data) {
           cachedResults[item.id] = {
              ...formatExtractedData(item.extracted_data),
              inbox_id: item.id
           };
        }
      });
      setExtractionResults(prev => mergeCachedExtractions(prev, cachedResults));

      res.data.forEach(invoice => {
        if (!cachedResults[invoice.id]) {
           addToExtractionQueue(invoice, 0, false);
        }
      });
    } catch (err) {
      setStatus({ type: 'error', message: 'Sync failed.' });
    }
    setLoading(false);
  };

  const deleteInboxItem = async (id, e) => {
    e.stopPropagation();
    if (!window.confirm("Remove this item from your inbox?")) return;
    
    try {
      await axios.delete(`${API_BASE}/inbox/${id}`);
      setEmails(prev => prev.filter(email => email.id !== id));
      if (currentInvoice?.id === id) {
        setCurrentInvoice(null);
        setFormData(null);
      }
      const newResults = { ...extractionResults };
      delete newResults[id];
      setExtractionResults(newResults);
    } catch (err) {
      console.error("Failed to delete", err);
    }
  };

  const fetchPrompts = async () => {
    try {
      const res = await axios.get(`${API_BASE}/prompts`);
      if (res.data && res.data.length > 0) {
        setPrompts(res.data);
      }
    } catch (err) {
      console.error("Failed to fetch prompts", err);
    }
  };

  const [logSortBy, setLogSortBy] = useState('submission'); // 'submission' or 'invoice'

  const fetchLog = async () => {
    try {
      const res = await axios.get(`${API_BASE}/log`);
      setLogData(res.data.map(item => ({
        hash: item.hash,
        filename: item.filename,
        receipt_id: item.receipt_id,
        date: item.date, // submission date
        invoice_date: item.invoice_date,
        supplier_name: item.supplier_name,
        data: item.data,
        drive_id: item.drive_id
      })));
    } catch (err) {
      console.error("Failed to fetch log", err);
    }
  };

  const getSortedLogData = () => {
    return [...logData].sort((a, b) => {
      if (logSortBy === 'invoice') {
        const dateA = new Date(a.invoice_date || a.date);
        const dateB = new Date(b.invoice_date || b.date);
        return dateB - dateA;
      }
      return new Date(b.date) - new Date(a.date);
    });
  };

  const addToExtractionQueue = (invoice, modelId = 0, force = false) => {
    queueRef.current.push({ invoice, modelId, force });
    processQueue();
  };

  const processQueue = async () => {
    if (activeCountRef.current >= 3 || queueRef.current.length === 0) return;

    activeCountRef.current++;
    const { invoice, modelId, force } = queueRef.current.shift();
    
    try {
      await startBackgroundExtraction(invoice, modelId, force);
    } finally {
      activeCountRef.current--;
      processQueue();
    }
  };

  const startBackgroundExtraction = async (invoice, modelId = 0, force = false) => {
    const key = force ? `${invoice.id}-force-${Date.now()}` : invoice.id;
    if (!force && (extractionResults[invoice.id] || processingRef.current.has(invoice.id))) return;

    processingRef.current.add(key);
    setProcessingIds(new Set(processingRef.current));

    try {
      const res = await axios.post(`${API_BASE}/analyze`, {
        ...invoice,
        model_id: modelId,
        force_reprocess: force
      });
      
      if (res.data.error) {
        setExtractionResults(prev => ({ ...prev, [invoice.id]: { error: res.data.error } }));
      } else {
        // Backend returns flattened normalized data or wrapper
        const data = res.data.data || res.data;
        const processedData = {
          ...formatExtractedData(data),
          inbox_id: data.id || invoice.id,
          model_used: res.data.model_used || data.model_used
        };
        setExtractionResults(prev => ({ ...prev, [invoice.id]: processedData }));
      }
    } catch (err) {
      console.error(`Extraction failed for ${invoice.id}`, err);
      setExtractionResults(prev => ({ ...prev, [invoice.id]: { error: "Network Error" } }));
    } finally {
      processingRef.current.delete(key);
      setProcessingIds(new Set(processingRef.current));
    }
  };

  const handleFileUpload = async (event) => {
    const files = Array.from(event.target.files);
    if (files.length === 0) return;

    for (const file of files) {
      const reader = new FileReader();
      reader.onload = async (e) => {
        const base64Data = e.target.result.split(',')[1];
        const tempId = `upload-${Date.now()}-${Math.random().toString(36).substr(2, 5)}`;
        
        const invoice = {
          id: tempId,
          filename: file.name,
          data: base64Data,
          mimeType: file.type,
          date: new Date().toISOString()
        };
        
        // OPTIMISTIC UPDATE: Add to inbox immediately
        setEmails(prev => [invoice, ...prev]);
        
        try {
          const res = await axios.post(`${API_BASE}/analyze`, invoice);
          if (res.data.is_duplicate) {
             // Mark as duplicate in UI and keep the tempId in the list
             setExtractionResults(prev => ({ 
                ...prev, 
                [tempId]: { 
                   ...res.data, 
                   is_duplicate: true, 
                   duplicate_location: res.data.location,
                   supplier_name: res.data.supplier_name || 'Duplicate File'
                } 
             }));
          } else if (res.data.id) {
             const realId = res.data.id;
             
             // UPDATE currentInvoice if it's the one we just processed
             setCurrentInvoice(prev => {
                if (prev?.id === tempId) return { ...invoice, id: realId };
                return prev;
             });

             setEmails(prev => {
                const listWithoutTemp = prev.filter(em => em.id !== tempId);
                const exists = listWithoutTemp.find(em => em.id === realId);
                if (exists) return listWithoutTemp;
                return [{ ...invoice, id: realId }, ...listWithoutTemp];
             });

             // Store under BOTH IDs during the transition to be safe
             const extractedData = res.data.data || res.data;
             const formatted = {
                ...formatExtractedData(extractedData),
                inbox_id: realId,
                model_used: res.data.model_used
             };
             
             setExtractionResults(prev => ({ 
                ...prev, 
                [realId]: formatted,
                [tempId]: formatted 
             }));
          }
        } catch (err) {
          console.error("Upload failed", err);
          setEmails(prev => prev.filter(email => email.id !== tempId));
        }
      };
      reader.readAsDataURL(file);
    }
    if (fileInputRef.current) fileInputRef.current.value = "";
  };

  const handleDeepScan = async () => {
    if (!currentInvoice) return;
    setLoading(true);
    try {
      const res = await axios.post(`${API_BASE}/deep-scan-supplier`, {
        data: currentInvoice.data,
        mimeType: currentInvoice.mimeType
      });
      if (res.data) {
        setNewSupplierModalData(prev => ({
          ...prev,
          name: res.data.full_name || prev.name,
          vat: res.data.vat_number || prev.vat,
          email: res.data.email || prev.email,
          address: res.data.address || prev.address,
          website: res.data.website || prev.website,
          telephone: res.data.telephone || prev.telephone,
          postcode: res.data.postcode || prev.postcode
        }));
      }
    } catch (err) {
      console.error("Deep scan failed", err);
    }
    setLoading(false);
  };

  const createNewSupplier = async () => {
    setSupplierModalError(null);
    if (!newSupplierData.name?.trim() || !newSupplierData.code?.trim()) {
      setSupplierModalError('Name and supplier code are required.');
      return;
    }
    setLoading(true);
    try {
      const res = await axios.post(`${API_BASE}/suppliers`, { 
        name: newSupplierData.name,
        code: newSupplierData.code,
        vat: newSupplierData.vat,
        email: newSupplierData.email,
        address: newSupplierData.address,
        website: newSupplierData.website,
        telephone: newSupplierData.telephone,
        postcode: newSupplierData.postcode,
        currency_id: newSupplierData.currency_id,
        nominal_id: newSupplierData.nominal_id
      });
      const newSupplier = { 
        id: res.data.supplier_id, 
        name: res.data.name, 
        code: newSupplierData.code,
        nominal_id: newSupplierData.nominal_id 
      };
      
      setMetadata(prev => ({
        ...prev,
        suppliers: [newSupplier, ...prev.suppliers]
      }));
      
      const newLines = [...(formData.line_items || [{description: '', unit_net: 0, vat_rate_id: 1, nominal_code_id: 5000}])];
      newLines[0] = { ...newLines[0], nominal_code_id: newSupplierData.nominal_id };

      setFormData(prev => ({ 
        ...prev, 
        supplier_id: res.data.supplier_id,
        line_items: newLines
      }));
      setSupplierModalError(null);
      setShowSupplierModal(false);
      setStatus({ type: 'success', message: `Supplier '${res.data.name}' created!` });
    } catch (err) {
      const msg = err.response?.data?.error || err.response?.data?.title || err.message || 'Failed to create supplier.';
      setSupplierModalError(msg);
      setStatus({ type: 'error', message: msg });
    }
    setLoading(false);
  };

  const handlePost = async () => {
    // 🛡️ GOOGLE DRIVE CONNECTIVITY CHECK
    if (!gdriveConnected) {
      const loginNow = window.confirm("Google Drive is not connected. Log in to Google Drive now?\n\nClick Cancel to post to KashFlow without archiving the PDF.");
      if (loginNow) {
        await connectGDrive();
        return;
      }
    }

    setLoading(true);
    try {
      const payload = {
        invoice: {
          supplier_id: formData.supplier_id,
          supplier_name: formData.supplier_name,
          date: formData.date,
          reference: formData.reference,
          currency_code: (formData.currency_code || 'GBP').toUpperCase(),
          vat_total: formData.vat_total,
          total: formData.total,
          ...((formData.currency_code || 'GBP').toUpperCase() !== 'GBP' && statedExchangeRate(formData.exchange_rate)
            ? { exchange_rate: statedExchangeRate(formData.exchange_rate) }
            : {}),
          lines: formData.line_items.map(l => ({
            ...l,
            quantity: 1, // Always 1
            unit_net: l.unit_net || 0,
            vat_rate_id: l.vat_rate_id, // Remove || 1 to avoid invalid ID matching
            nominal_code_id: l.nominal_code_id || 5000
          }))
        },
        file_hash: formData.file_hash,
        filename: formData.filename,
        file_base64: formData.file_base64,
        inbox_id: formData.inbox_id
      };
      const confirmRes = await axios.post(`${API_BASE}/confirm`, payload);
      if (confirmRes.data?.drive_error) {
        const driveMsg = confirmRes.data.drive_error;
        setGdriveConnected(false);
        setStatus({ type: 'error', message: `Posted to KashFlow, but Google Drive upload failed: ${driveMsg}` });
        if (confirmRes.data.drive_auth_error) {
          const loginNow = window.confirm("Google Drive needs you to log in again. The receipt was posted to KashFlow.\n\nOpen Google sign-in now?");
          if (loginNow) {
            await connectGDrive();
            return;
          }
        }
      } else {
        setStatus({ type: 'success', message: 'Receipt posted to KashFlow.' });
      }
      
      const remainingEmails = emails.filter(e => e.id !== currentInvoice.id);
      setEmails(remainingEmails);
      setCurrentInvoice(null);
      setFormData(null);
      
      const newResults = { ...extractionResults };
      delete newResults[currentInvoice.id];
      setExtractionResults(newResults);
    } catch (err) {
      const msg = err.response?.data?.error || "Failed to post to KashFlow.";
      setStatus({ type: 'error', message: msg });
    }
    setLoading(false);
  };

  const updatePrompt = async (field_key, new_prompt) => {
    try {
      await axios.post(`${API_BASE}/prompts`, { field_key, prompt: new_prompt });
      setPrompts(prev => prev.map(p => p.field_key === field_key ? { ...p, prompt: new_prompt } : p));
      setStatus({ type: 'success', message: 'AI Instruction updated.' });
    } catch (err) {
      setStatus({ type: 'error', message: 'Update failed.' });
    }
  };

  const handlePromptChange = (field_key, value) => {
    setPrompts(prev => prev.map(p => p.field_key === field_key ? { ...p, prompt: value } : p));
  };

  // Helper to get range-filtered nominals
  const getFilteredNominals = () => {
    const start = parseInt(prompts.find(p => p.field_key === 'purchase_range_start')?.prompt || '5000');
    const end = parseInt(prompts.find(p => p.field_key === 'purchase_range_end')?.prompt || '10000');
    
    return metadata.nominals.filter(n => {
        const codeNum = parseInt(n.code);
        return !isNaN(codeNum) && codeNum >= start && codeNum <= end;
    });
  };

  const reviewInstructions = currentInvoice?.instructions?.trim() || '';
  const instructionsBox = reviewInstructions ? (
    <div className="w-full rounded-[1.75rem] border-2 border-amber-400 bg-amber-50 px-6 py-5 text-left shadow-sm">
      <div className="flex items-center gap-2 text-amber-800">
        <Info size={16} />
        <span className="text-[10px] font-black uppercase tracking-[0.2em]">Instructions</span>
      </div>
      <p className="mt-3 text-base font-semibold leading-relaxed text-amber-950 whitespace-pre-wrap">{reviewInstructions}</p>
    </div>
  ) : null;

  return (
    <div className="flex flex-col h-screen bg-[#f8fafc] font-sans text-slate-900 overflow-hidden">
      
      {/* PREMIUM HEADER */}
      <header className="h-20 bg-white border-b border-slate-200 px-10 flex items-center justify-between shadow-[0_1px_3px_rgba(0,0,0,0.02)] z-30 flex-shrink-0">
        <div className="flex items-center gap-3 cursor-pointer" onClick={() => setShowSettings(false)}>
          <div className="w-10 h-10 bg-indigo-600 rounded-xl flex items-center justify-center shadow-lg shadow-indigo-100">
             <Zap className="text-white fill-current" size={22} />
          </div>
          <h1 className="text-2xl font-extrabold tracking-tight text-slate-900">
            Super Simple <span className="text-indigo-600">Receipts</span>
          </h1>
        </div>
        
        <div className="flex items-center gap-6">
          <div className="hidden lg:flex items-center gap-4 text-slate-400">
            <button
              type="button"
              onClick={() => gdriveConnected ? setShowSettings(true) : connectGDrive()}
              className={`flex items-center gap-2 px-3 py-1.5 rounded-full border ${gdriveConnected ? 'bg-emerald-50 text-emerald-700 border-emerald-100/50' : 'bg-rose-50 text-rose-700 border-rose-100'}`}
              title={gdriveConnected ? 'Google Drive connected' : 'Google Drive not connected — click to log in'}
            >
               <div className={`w-2 h-2 rounded-full ${gdriveConnected ? 'bg-emerald-500 animate-pulse' : 'bg-rose-500'}`}></div>
               <span className="text-xs font-bold tracking-tight">{gdriveConnected ? 'Drive Connected' : 'Drive Offline'}</span>
            </button>
            <button 
              onClick={handleCopyEmail}
              className={`flex items-center gap-2 text-sm font-semibold transition-all duration-300 px-3 py-1.5 rounded-xl ${copied ? 'bg-indigo-600 text-white shadow-lg shadow-indigo-100' : 'text-slate-500 hover:bg-slate-100'}`}
              title="Copy to Clipboard"
            >
              {copied ? <CheckCircle size={16} /> : <Mail size={16} />}
              <span>{copied ? 'Copied!' : 'receipts@supersimple.ai'}</span>
            </button>
          </div>
          
          <div className="h-8 w-px bg-slate-200 mx-2"></div>

          <div className="relative">
            <button 
              onClick={() => setShowMenu(!showMenu)}
              className={`p-2.5 rounded-xl transition-all ${(showSettings || showLog || showMenu) ? 'bg-indigo-600 text-white shadow-lg' : 'text-slate-400 hover:bg-slate-100'}`}
              title="Options"
            >
              <SettingsIcon size={22} />
            </button>

            {showMenu && (
              <div className="absolute right-0 mt-3 w-56 bg-white rounded-2xl shadow-2xl border border-slate-100 p-2 z-50 animate-in fade-in slide-in-from-top-2 duration-200">
                <button
                  onClick={() => {
                    setShowSettings(true);
                    setShowLog(false);
                    setShowPrompts(false);
                    setShowMenu(false);
                  }}
                  className="w-full flex items-center gap-3 px-4 py-3 hover:bg-slate-50 rounded-xl transition-colors text-left"
                >
                  <div className="w-8 h-8 bg-indigo-50 text-indigo-600 rounded-lg flex items-center justify-center">
                    <SettingsIcon size={18} />
                  </div>
                  <span className="text-sm font-bold text-slate-700">Settings</span>
                </button>                <button
                  onClick={() => {
                    setShowPrompts(true);
                    setShowSettings(false);
                    setShowLog(false);
                    setShowMenu(false);
                  }}
                  className="w-full flex items-center gap-3 px-4 py-3 hover:bg-slate-50 rounded-xl transition-colors text-left"
                >
                  <div className="w-8 h-8 bg-amber-50 text-amber-600 rounded-lg flex items-center justify-center">
                    <Hash size={18} />
                  </div>
                  <span className="text-sm font-bold text-slate-700">AI Extraction Instructions</span>
                </button>
                <button
                  onClick={() => {
                    setShowLog(true);
                    setShowSettings(false);
                    setShowPrompts(false);
                    setShowMenu(false);
                    fetchLog();
                  }}
                  className="w-full flex items-center gap-3 px-4 py-3 hover:bg-slate-50 rounded-xl transition-colors text-left"
                >
                  <div className="w-8 h-8 bg-emerald-50 text-emerald-600 rounded-lg flex items-center justify-center">
                    <Clock size={18} />
                  </div>
                  <span className="text-sm font-bold text-slate-700">Submission Log</span>
                </button>              </div>
            )}
          </div>

          <label className="group flex items-center gap-3 bg-indigo-600 text-white px-5 py-2.5 rounded-2xl cursor-pointer hover:bg-indigo-700 transition-all shadow-xl shadow-indigo-100 active:scale-95" title="Upload Receipts">
            <span className="text-sm font-bold">Upload</span>
            <Upload size={20} />
            <input type="file" ref={fileInputRef} className="hidden" onChange={handleFileUpload} accept=".pdf,.html" multiple />
          </label>
        </div>
      </header>

      {showSettings ? (
        <main className="flex-1 overflow-y-auto p-12 bg-white">
          <div className="max-w-4xl mx-auto">
             <div className="flex items-center justify-between mb-8">
                <div>
                   <h2 className="text-3xl font-black text-slate-900 leading-tight">Settings</h2>
                   <p className="text-slate-400 font-bold uppercase tracking-[0.2em] text-[10px] mt-2">Model Management & Integration</p>
                </div>
                <button onClick={() => setShowSettings(false)} className="p-2 bg-slate-100 text-slate-600 rounded-xl hover:bg-slate-200 transition-colors">
                   <X size={20} />
                </button>
             </div>

             {/* Google Drive Integration */}
             <div className="mb-12 bg-indigo-50 border border-indigo-100 rounded-[2.5rem] p-8 shadow-sm">
                <div className="flex items-center justify-between">
                    <div className="flex items-center gap-6">
                    <div className={`w-16 h-16 rounded-[1.5rem] flex items-center justify-center shadow-lg ${gdriveConnected ? 'bg-emerald-500 text-white' : 'bg-white text-indigo-600 border border-indigo-100'}`}>
                        <Globe size={32} />
                    </div>
                    <div>
                        <h3 className="text-xl font-black text-slate-900">Google Drive Storage</h3>
                        <p className="text-xs font-bold text-slate-400 uppercase tracking-widest mt-1">
                            {gdriveConnected ? 'Connected: PDFs will be stored in "SS Receipts"' : 'Not connected — PDFs will not be archived until you reconnect'}
                        </p>
                    </div>
                    </div>
                    {gdriveConnected ? (
                    <button 
                        onClick={disconnectGDrive}
                        className="bg-white border-2 border-slate-100 text-rose-600 px-6 py-3 rounded-2xl text-xs font-black uppercase tracking-widest hover:bg-rose-50 hover:border-rose-100 transition-all"
                    >
                        Disconnect
                    </button>
                    ) : (
                    <button 
                        disabled={gdriveNeedsConfig}
                        onClick={connectGDrive}
                        className={`px-8 py-4 rounded-[1.5rem] text-xs font-black uppercase tracking-widest transition-all shadow-xl flex items-center gap-3 ${gdriveNeedsConfig ? 'bg-slate-200 text-slate-400 cursor-not-allowed shadow-none' : 'bg-indigo-600 text-white hover:bg-indigo-700 shadow-indigo-100'}`}
                    >
                        <LinkIcon size={18} /> Connect My Drive
                    </button>
                    )}
                </div>

                {!gdriveConnected && gdriveNeedsConfig && (
                    <div className="mt-8 pt-8 border-t border-indigo-100/50">
                        <p className="text-[10px] font-bold text-slate-400 uppercase tracking-widest mb-6">Setup Required: Enter Google Cloud Credentials</p>
                        <div className="grid grid-cols-2 gap-4">
                            <div className="space-y-2">
                                <label className="text-[9px] font-black uppercase tracking-tighter text-indigo-600 ml-1">Client ID</label>
                                <input 
                                    type="text" 
                                    value={gdriveConfig.client_id}
                                    onChange={(e) => setGdriveConfig({...gdriveConfig, client_id: e.target.value})}
                                    className="w-full bg-white border border-indigo-100 rounded-xl px-4 py-3 text-xs font-bold focus:ring-2 focus:ring-indigo-500 outline-none"
                                    placeholder="e.g. 12345-abcde.apps.googleusercontent.com"
                                />
                            </div>
                            <div className="space-y-2 relative">
                                <label className="text-[9px] font-black uppercase tracking-tighter text-indigo-600 ml-1">Client Secret</label>
                                <div className="flex gap-2">
                                    <input 
                                        type="password" 
                                        value={gdriveConfig.client_secret}
                                        onChange={(e) => setGdriveConfig({...gdriveConfig, client_secret: e.target.value})}
                                        className="flex-1 bg-white border border-indigo-100 rounded-xl px-4 py-3 text-xs font-bold focus:ring-2 focus:ring-indigo-500 outline-none"
                                        placeholder="••••••••••••••••"
                                    />
                                    <button 
                                        onClick={saveGDriveConfig}
                                        className="bg-indigo-600 text-white px-6 rounded-xl text-[10px] font-black uppercase tracking-widest hover:bg-indigo-700 transition-all shadow-md shadow-indigo-100"
                                    >
                                        Save
                                    </button>
                                </div>
                            </div>
                        </div>
                        <div className="mt-4 p-4 bg-amber-50 rounded-2xl border border-amber-100">
                             <p className="text-[10px] font-bold text-amber-700 leading-relaxed uppercase tracking-tight">
                                <span className="font-black">Help:</span> You must register an app in the <a href="https://console.cloud.google.com" target="_blank" className="underline">Google Cloud Console</a>. Enable "Google Drive API" and add <span className="font-black">http://localhost:5270/api/google-drive/callback</span> to Authorized Redirect URIs.
                             </p>
                        </div>
                    </div>
                )}
             </div>

             {/* AI Models Management - Simplified List */}
             <div className="mb-12">
                <div className="flex items-center justify-between mb-6">
                  <div>
                    <h3 className="text-xl font-black text-slate-900">AI Models & Providers</h3>
                    <p className="text-[10px] font-bold text-slate-400 uppercase tracking-widest mt-1">Select the model used for extraction</p>
                  </div>
                  <button 
                    onClick={() => {
                      setEditingModel({ providerName: '', modelName: '', hostUrl: '', apiKey: '', isDefault: aiModels.length === 0 });
                      setShowAddModel(true);
                    }}
                    className="flex items-center gap-2 bg-indigo-600 text-white px-4 py-2 rounded-xl text-xs font-black uppercase tracking-widest hover:bg-indigo-700 transition-all shadow-lg shadow-indigo-100"
                  >
                    <Plus size={16} /> Add Model
                  </button>
                </div>
                
                <div className="bg-white rounded-[2rem] border-2 border-slate-100 overflow-hidden shadow-sm">
                  {aiModels.map((model, index) => (
                    <div key={model.id} className={`flex items-center justify-between p-5 ${index !== aiModels.length - 1 ? 'border-b border-slate-50' : ''} hover:bg-slate-50 transition-colors`}>
                      <div className="flex items-center gap-4">
                        <div className={`w-10 h-10 rounded-xl flex items-center justify-center ${model.isDefault ? 'bg-indigo-600 text-white' : 'bg-slate-100 text-slate-400'}`}>
                          <Zap size={18} />
                        </div>
                        <div>
                          <div className="flex items-center gap-2">
                            <span className="font-black text-slate-900">{model.modelName}</span>
                            {model.isDefault && <span className="text-[8px] font-black uppercase bg-indigo-100 text-indigo-600 px-2 py-0.5 rounded-full">Default</span>}
                            {model.useReasoning && <span className="text-[8px] font-black uppercase bg-amber-100 text-amber-600 px-2 py-0.5 rounded-full">Reasoning</span>}
                          </div>
                          <p className="text-[10px] font-bold text-slate-400 uppercase tracking-widest">{model.providerName} • {model.hostUrl}</p>
                        </div>
                      </div>
                      <div className="flex items-center gap-2">
                        <button onClick={() => { setEditingModel({ ...model, apiKey: model.apiKey || '' }); setShowAddModel(true); }} className="p-2 text-slate-400 hover:text-indigo-600 transition-colors"><SettingsIcon size={16} /></button>
                        {!model.isDefault && <button onClick={() => deleteAiModel(model.id)} className="p-2 text-slate-400 hover:text-rose-600 transition-colors"><Trash2 size={16} /></button>}
                      </div>
                    </div>
                  ))}
                </div>
             </div>

             <div className="mt-20 pt-10 border-t border-slate-100 text-center">
                <p className="text-xs font-black text-slate-300 uppercase tracking-[0.5em]">Super Simple Engine v2.5</p>
             </div>
          </div>
        </main>
      ) : showPrompts ? (
        <main className="flex-1 overflow-y-auto p-12 bg-white">
          <div className="max-w-6xl mx-auto">
             <div className="flex items-center justify-between mb-8">
                <div>
                   <h2 className="text-3xl font-black text-slate-900 leading-tight">Extraction Instructions</h2>
                   <p className="text-slate-400 font-bold uppercase tracking-[0.2em] text-[10px] mt-2">LLM Prompt Configuration</p>
                </div>
                <button onClick={() => setShowPrompts(false)} className="p-2 bg-slate-100 text-slate-600 rounded-xl hover:bg-slate-200 transition-colors">
                   <X size={20} />
                </button>
             </div>

             <div className="bg-white border border-slate-200 rounded-[2.5rem] overflow-hidden shadow-sm">
                <table className="w-full text-left border-collapse">
                  <thead>
                    <tr className="bg-slate-50 border-b border-slate-200">
                      <th className="px-8 py-5 text-[10px] font-black uppercase tracking-widest text-slate-400 w-1/4">Field / ID</th>
                      <th className="px-8 py-5 text-[10px] font-black uppercase tracking-widest text-slate-400 w-3/4">AI Extraction Instruction (LLM Prompt)</th>
                    </tr>
                  </thead>
                  <tbody className="divide-y divide-slate-100">
                    {prompts.map((p) => (
                      <tr key={p.field_key} className="hover:bg-slate-50/50 transition-colors group">
                        <td className="px-8 py-6 border-r border-slate-100">
                          <h3 className="text-sm font-black text-slate-800">{p.field_label || p.field_key}</h3>
                          <code className="text-[9px] font-bold text-slate-400 uppercase tracking-tighter mt-1 block">id: {p.field_key}</code>
                        </td>
                        <td className="px-8 py-4">
                          <textarea 
                            className="w-full bg-transparent border-none rounded-xl p-2 text-sm font-medium text-slate-600 focus:ring-2 focus:ring-indigo-500/10 transition-all outline-none leading-relaxed resize-none group-hover:text-slate-900"
                            rows="2"
                            value={p.prompt}
                            onChange={(e) => {
                              const newPrompts = prompts.map(pr => pr.field_key === p.field_key ? {...pr, prompt: e.target.value} : pr);
                              setPrompts(newPrompts);
                            }}
                            onBlur={() => updatePrompt(p.field_key, p.prompt)}
                          />
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
             </div>

             <div className="mt-20 pt-10 border-t border-slate-100 text-center">
                <p className="text-xs font-black text-slate-300 uppercase tracking-[0.5em]">Super Simple Engine v2.5</p>
             </div>
          </div>
        </main>
      ) : showLog ? (
        <main className="flex-1 overflow-y-auto p-12 bg-white">
          <div className="max-w-4xl mx-auto">
             <div className="flex items-center justify-between mb-12">
                <div>
                   <h2 className="text-3xl font-black text-slate-900 leading-tight">Submission Log</h2>
                   <p className="text-slate-400 font-bold uppercase tracking-[0.2em] text-[10px] mt-2">History of KashFlow Exports</p>
                </div>
                <div className="flex items-center gap-4">
                  <div className="flex items-center gap-2 bg-slate-100 px-4 py-2 rounded-xl border border-slate-200">
                    <label className="text-[10px] font-black uppercase tracking-widest text-slate-400">Sort By:</label>
                    <select 
                      value={logSortBy}
                      onChange={(e) => setLogSortBy(e.target.value)}
                      className="bg-transparent border-none outline-none text-[10px] font-black uppercase tracking-widest text-indigo-600 cursor-pointer"
                    >
                      <option value="submission">Submission Date</option>
                      <option value="invoice">Invoice Date</option>
                    </select>
                  </div>
                  <button onClick={() => setShowLog(false)} className="p-2 bg-slate-100 text-slate-600 rounded-xl hover:bg-slate-200 transition-colors">
                     <X size={20} />
                  </button>
                </div>
             </div>

             <div className="space-y-3">
                {logData.length === 0 ? (
                  <div className="py-20 text-center bg-slate-50 rounded-[3rem] border-2 border-dashed border-slate-200">
                    <p className="text-slate-400 font-bold uppercase tracking-widest">No submissions recorded yet.</p>
                  </div>
                ) : (
                  getSortedLogData().map((log, idx) => (
                    <div key={log.hash} className="group">
                      <div 
                        onClick={() => setExpandedLogHash(expandedLogHash === log.hash ? null : log.hash)}
                        className={`bg-white border ${expandedLogHash === log.hash ? 'border-indigo-200 ring-2 ring-indigo-50 shadow-md' : 'border-slate-100 shadow-sm'} rounded-2xl p-4 hover:shadow-md transition-all flex items-center justify-between cursor-pointer`}
                      >
                         <div className="flex items-center gap-4 flex-1 min-w-0">
                            <div className={`w-10 h-10 ${expandedLogHash === log.hash ? 'bg-indigo-600 text-white' : 'bg-emerald-50 text-emerald-600'} rounded-xl flex items-center justify-center transition-colors`}>
                               <CheckCircle size={20} />
                            </div>
                            <div className="flex-1 min-w-0">
                               <div className="flex items-center gap-3">
                                  <h3 className="text-sm font-black text-slate-800 truncate">{log.supplier_name || 'Unknown Supplier'}</h3>
                                  <span className="text-[10px] font-black text-slate-400 uppercase tracking-widest bg-slate-50 px-2 py-0.5 rounded-full border border-slate-100">ID: #{log.receipt_id}</span>
                               </div>
                               <div className="flex items-center gap-2 mt-0.5">
                                  <p className="text-xs font-bold text-slate-400 truncate max-w-[200px]">{log.filename}</p>
                                  <div className="w-1 h-1 bg-slate-200 rounded-full"></div>
                                  <code className="text-[10px] font-bold text-slate-300 uppercase tracking-tighter">Hash: {log.hash?.substring(0, 12)}</code>
                               </div>
                            </div>
                         </div>
                         <div className="flex items-center gap-6">
                            {log.drive_id && (
                              <a 
                                href={`https://drive.google.com/file/d/${log.drive_id}/view`} 
                                target="_blank" 
                                rel="noreferrer"
                                onClick={(e) => e.stopPropagation()}
                                className="flex items-center gap-2 text-[10px] font-black uppercase tracking-widest text-indigo-600 hover:text-indigo-700 transition-colors bg-indigo-50 px-3 py-1.5 rounded-xl border border-indigo-100"
                              >
                                <Globe size={14} /> Drive
                              </a>
                            )}
                            <div className="text-right flex items-center gap-4">
                                <div>
                                   <p className="text-[8px] font-black text-slate-300 uppercase tracking-widest leading-none mb-1">Invoice</p>
                                   <p className="text-xs font-black text-slate-900 leading-none">{log.invoice_date ? new Date(log.invoice_date).toLocaleDateString(undefined, { day: 'numeric', month: 'short' }) : '---'}</p>
                                </div>
                                <div className="w-px h-6 bg-slate-100"></div>
                                <div>
                                   <p className="text-[8px] font-black text-slate-300 uppercase tracking-widest leading-none mb-1">Submitted</p>
                                   <p className="text-xs font-black text-slate-600 leading-none">{new Date(log.date).toLocaleDateString(undefined, { day: 'numeric', month: 'short' })}</p>
                                </div>
                            </div>
                         </div>
                      </div>
                      
                      {expandedLogHash === log.hash && (
                        <div className="mt-2 ml-4 mr-4 p-6 bg-slate-50 rounded-3xl border border-slate-100 animate-in fade-in slide-in-from-top-2 duration-300">
                          <h4 className="text-[10px] font-black uppercase tracking-[0.2em] text-indigo-600 mb-4 flex items-center gap-2">
                             <LinkIcon size={12} />
                             Full Extraction Context
                          </h4>
                          <div className="grid grid-cols-2 gap-8">
                             <div className="space-y-4">
                                <div>
                                   <p className="text-[9px] font-black text-slate-400 uppercase tracking-widest mb-1">Raw JSON Payload</p>
                                   <div className="bg-white border border-slate-200 rounded-2xl p-4 overflow-auto max-h-[300px]">
                                      <pre className="text-[11px] font-mono text-slate-600">
                                         {JSON.stringify(log.data, null, 2)}
                                      </pre>
                                   </div>
                                </div>
                             </div>
                             <div className="space-y-6">
                                <div>
                                   <p className="text-[9px] font-black text-slate-400 uppercase tracking-widest mb-2">Performance Metrics</p>
                                   <div className="grid grid-cols-2 gap-3">
                                      <div className="bg-white border border-slate-200 rounded-2xl p-3">
                                         <p className="text-[9px] font-black text-slate-400 uppercase tracking-widest mb-1">Time</p>
                                         <p className="text-xs font-black text-slate-800">{log.data?._stats?.processing_time}s</p>
                                      </div>
                                      <div className="bg-white border border-slate-200 rounded-2xl p-3">
                                         <p className="text-[9px] font-black text-slate-400 uppercase tracking-widest mb-1">Tokens</p>
                                         <p className="text-xs font-black text-slate-800">{log.data?._stats?.input_tokens + log.data?._stats?.output_tokens}</p>
                                      </div>
                                   </div>
                                </div>
                                <div>
                                   <p className="text-[9px] font-black text-slate-400 uppercase tracking-widest mb-2">Line Items Summary</p>
                                   <div className="space-y-2">
                                      {log.data?.line_items?.map((item, i) => (
                                         <div key={i} className="bg-white border border-slate-200 rounded-xl p-3 flex justify-between items-center">
                                            <p className="text-xs font-bold text-slate-700 truncate max-w-[150px]">{item.description}</p>
                                            <p className="text-xs font-black text-slate-900">£{Number(item.unit_net).toFixed(2)}</p>
                                         </div>
                                      ))}
                                   </div>
                                </div>
                             </div>
                          </div>
                        </div>
                      )}
                    </div>
                  ))
                )}
             </div>
          </div>
        </main>
      ) : (
        <>
          {/* HORIZONTAL INBOX */}
          <section className="bg-white border-b border-slate-200 px-10 py-6 flex-shrink-0">
            <div className="flex items-center justify-between mb-5">
              <div className="flex items-center gap-3">
                <div className="p-1.5 bg-indigo-50 rounded-lg text-indigo-600">
                  <Mail size={16} />
                </div>
                <h2 className="text-sm font-extrabold uppercase tracking-[0.2em] text-slate-400">Inbox Queue</h2>
              </div>
              <button onClick={fetchEmails} className="text-xs font-bold text-indigo-600 hover:text-indigo-700 flex items-center gap-2 group transition-all">
                 Sync New Receipts
                 <ChevronRight size={14} className="group-hover:translate-x-1 transition-transform" />
              </button>
            </div>
            
            <div className="flex gap-6 overflow-x-auto pb-4 -mb-4 snap-x">
              {emails.length === 0 ? (
                <div className="flex-1 py-8 bg-slate-50 border-2 border-dashed border-slate-200 rounded-[2rem] text-center">
                   <p className="text-sm text-slate-400 font-bold uppercase tracking-widest">Inbox Empty</p>
                </div>
              ) : (
                emails.map((email) => {
                  const result = extractionResults[email.id];
                  const isProcessing = processingIds.has(email.id);
                  
                  return (
                    <div 
                      key={email.id}
                      onClick={() => setCurrentInvoice(email)}
                      className={`flex-none w-80 group p-5 rounded-[1.5rem] border-2 cursor-pointer transition-all duration-300 flex items-center gap-4 relative overflow-hidden snap-start ${currentInvoice?.id === email.id ? 'bg-white border-indigo-600 shadow-2xl scale-[1.02]' : (result?.is_duplicate ? 'bg-rose-50 border-rose-500 shadow-sm' : 'bg-slate-50 border-transparent hover:border-slate-300 hover:bg-white')}`}
                    >
                      <div className={`p-3 rounded-2xl transition-colors ${currentInvoice?.id === email.id ? 'bg-indigo-600 text-white' : (isProcessing ? 'bg-indigo-100 text-indigo-500' : (result?.is_duplicate ? 'bg-rose-600 text-white shadow-lg' : 'bg-white text-slate-400 shadow-sm border border-slate-100 group-hover:text-indigo-600'))}`}>
                        {isProcessing ? <Loader2 size={22} className="animate-spin" /> : (result?.is_duplicate ? <AlertCircle size={22} /> : <FileText size={22} />)}
                      </div>
                      <div className="flex-1 min-w-0">
                        <p className={`text-sm font-extrabold truncate ${currentInvoice?.id === email.id ? 'text-slate-900' : (result?.is_duplicate ? 'text-rose-900' : 'text-slate-600 group-hover:text-slate-900')}`}>
                          {result?.supplier_name || email.filename}
                        </p>
                        <div className="flex items-center gap-2 mt-1">
                          {isProcessing ? (
                            <span className="text-[10px] text-indigo-500 font-black uppercase tracking-widest animate-pulse">Extracting...</span>
                          ) : result?.is_duplicate ? (
                            <span className="text-[10px] text-rose-600 font-black uppercase tracking-widest">Duplicate Detected ({result.duplicate_location})</span>
                          ) : (
                            <span className="text-[10px] text-slate-400 font-bold uppercase tracking-widest">
                               {result?.date ? new Date(result.date).toLocaleDateString(undefined, {month:'short', day:'numeric'}) : new Date(email.date).toLocaleDateString(undefined, {month:'short', day:'numeric'})}
                            </span>
                          )}
                        </div>
                      </div>

                      {/* Trash Icon for Deletion */}
                      <button 
                        onClick={(e) => deleteInboxItem(email.id, e)}
                        className="p-2 text-slate-300 hover:text-rose-500 transition-colors rounded-lg hover:bg-rose-50"
                      >
                         <Trash2 size={18} />
                      </button>

                      {currentInvoice?.id === email.id && (
                        <div className="absolute top-0 right-0 w-8 h-8 bg-indigo-600 flex items-center justify-center rounded-bl-2xl text-white">
                          <ArrowRight size={14} />
                        </div>
                      )}
                    </div>
                  );
                })
              )}
            </div>
          </section>

          {/* WORKING AREA - 50/50 SPLIT */}
          <main className="flex-1 flex overflow-hidden">
            {currentInvoice ? (
              <div className="flex w-full h-full">
                {/* LEFT PANEL - DOCUMENT (Exactly 50%) */}
                <div className="w-1/2 h-full bg-slate-100 border-r border-slate-200 overflow-hidden flex flex-col">
                  <div className="flex-1 overflow-hidden bg-slate-200">
                    <Worker workerUrl="https://unpkg.com/pdfjs-dist@3.4.120/build/pdf.worker.min.js">
                      <Viewer 
                        fileUrl={`data:application/pdf;base64,${currentInvoice.data}`}
                        plugins={[defaultLayoutPluginInstance]}
                      />
                    </Worker>
                  </div>
                </div>

                {/* RIGHT PANEL - SMART FORM (Exactly 50%) */}
                <div className="w-1/2 h-full bg-white overflow-y-auto flex flex-col">
                  {(reviewInstructions || processingIds.has(currentInvoice.id)) && (
                    <div className="pt-4 pb-4 px-12 border-b border-slate-50 flex items-start justify-between gap-6">
                      <div className="min-w-0 flex-1">
                        {instructionsBox}
                      </div>
                      {processingIds.has(currentInvoice.id) && (
                        <div className="flex shrink-0 items-center gap-3 bg-indigo-50 px-5 py-3 rounded-2xl border border-indigo-100">
                          <Loader2 className="animate-spin text-indigo-600" size={24} />
                          <span className="text-xs font-black text-indigo-600 uppercase tracking-widest">AI Extraction Active</span>
                        </div>
                      )}
                    </div>
                  )}

                  {formData ? (() => {
                      const currentNet = Math.round((parseFloat(formData?.line_items?.[0]?.unit_net) || 0) * 100) / 100;
                      const currentVat = Math.round((parseFloat(formData?.vat_total) || 0) * 100) / 100;
                      const currentTotal = Math.round((parseFloat(formData?.total) || 0) * 100) / 100;
                      const selectedVatId = formData?.line_items?.[0]?.vat_rate_id || 1;
                      const vatRateObj = metadata.vat_rates.find(v => v.id === selectedVatId);
                      const vatRate = vatRateObj?.rate || 0;
                      
                      const expectedVat = Math.round(currentNet * (vatRate / 100) * 100) / 100;
                      
                      // Only show invalid if metadata is actually loaded (prevents red flash on load)
                      const isVatInvalid = metadata.vat_rates.length > 0 && Math.abs(expectedVat - currentVat) > 0.011;
                      const isTotalInvalid = Math.abs((currentNet + currentVat) - currentTotal) > 0.011;

                      const handleBlur = (field, value) => {
                        const numericVal = parseFloat(value);
                        if (isNaN(numericVal)) return;
                        const formatted = numericVal.toFixed(2);
                        if (field === 'net') {
                           const currentLines = formData.line_items || [{description: '', unit_net: 0, vat_rate_id: 1, nominal_code_id: 5000}];
                           setFormData({...formData, line_items: [{...currentLines[0], unit_net: formatted}]});
                        } else if (field === 'vat') {
                           setFormData({...formData, vat_total: formatted});
                        } else if (field === 'total') {
                           setFormData({...formData, total: formatted});
                        }
                      };

                      return formData.error ? (
                        <div className="flex-1 flex flex-col items-center justify-center p-20 text-center space-y-6">
                          <div className="w-20 h-20 bg-rose-50 rounded-full flex items-center justify-center text-rose-600 shadow-xl shadow-rose-100">
                             <AlertCircle size={40} />
                          </div>
                          <div>
                            <h4 className="text-xl font-black text-slate-900">Extraction Failed</h4>
                            <p className="text-sm font-bold text-rose-500 mt-2 uppercase tracking-widest">{formData.error}</p>
                            <button onClick={() => startBackgroundExtraction(currentInvoice)} className="mt-8 px-6 py-3 bg-slate-900 text-white rounded-2xl font-black text-xs uppercase tracking-widest hover:bg-slate-800 transition-all">Retry Extraction</button>
                          </div>
                        </div>
                      ) : (
                        <div className="pt-8 px-12 pb-12 space-y-8 animate-in fade-in duration-700 slide-in-from-right-4">
                          
                          {/* Supplier Row */}
                          <div className="space-y-4">
                            <div className="flex justify-between items-end">
                              <label className="text-xs font-black uppercase tracking-widest text-indigo-600 block">Identified Supplier</label>
                              {(!formData.supplier_id && formData.supplier_name) && (
                                 <button 
                                  onClick={() => {
                                    setNewSupplierModalData({ 
                                      name: formData.supplier_name, 
                                      code: formData.supplier_name.replace(/[^a-zA-Z0-9]/g, '').substring(0, 12).toUpperCase(),
                                      vat: formData.supplier_vat || '',
                                      email: formData.supplier_email || '',
                                      address: formData.supplier_address || '',
                                      website: formData.supplier_website || '',
                                      telephone: formData.supplier_telephone || '',
                                      postcode: formData.supplier_postcode || '',
                                      currency_id: metadata.currencies.find(c => c.code === formData.currency_code)?.id || 0,
                                    nominal_id: formData.line_items?.[0]?.nominal_code_id || 5000
                                  });
                                  setSupplierModalError(null);
                                  setShowSupplierModal(true);
                                  handleDeepScan();
                                }} 
                                disabled={loading} 
                                className="flex items-center gap-2 text-[10px] font-black text-emerald-600 uppercase tracking-widest hover:text-emerald-700 transition-colors"
                               >
                                   <UserPlus size={14} /> Create as New Supplier?
                                 </button>
                              )}
                            </div>
                            <div className="relative">
                              <User className="absolute left-5 top-5 text-slate-400" size={22} />
                              <select 
                                value={formData.supplier_id || ''} 
                                onChange={(e) => {
                                  const sId = parseInt(e.target.value);
                                  const selectedSupplier = metadata.suppliers.find(s => s.id === sId);
                                  const newLines = [...(formData.line_items || [{description: '', unit_net: 0, vat_rate_id: 1, nominal_code_id: 5000}])];

                                  if (selectedSupplier?.nominal_id) {
                                    newLines[0] = { ...newLines[0], nominal_code_id: selectedSupplier.nominal_id };
                                  }

                                  setFormData({...formData, supplier_id: sId, line_items: newLines});

                                  // 💡 IMMEDIATE LEARNING: Link the extracted name to this supplier ID
                                  if (formData.supplier_name) {
                                    axios.post(`${API_BASE}/learn-supplier`, {
                                      alias: formData.supplier_name,
                                      supplier_id: sId
                                    }).catch(err => console.error("Immediate learning failed", err));
                                  }
                                }} 
                                className={`w-full border-2 rounded-3xl pl-14 pr-12 py-5 text-lg font-bold focus:border-indigo-600 focus:ring-0 transition-all bg-slate-50 outline-none appearance-none cursor-pointer ${!formData.supplier_id ? 'border-rose-200 text-rose-600' : 'border-slate-100 text-slate-900'}`}
                              >                                <option value="">
                                  {formData.supplier_name ? `${formData.supplier_name.toUpperCase()} - NOT FOUND` : 'Choose from KashFlow...'}
                                </option>
                                {[...metadata.suppliers].sort((a, b) => a.name.localeCompare(b.name)).map(s => (
                                  <option key={s.id} value={s.id}>
                                    {s.name} ({s.code || 'NO CODE'})
                                  </option>
                                ))}
                              </select>
                              <ChevronDown className="absolute right-5 top-6 text-slate-400 pointer-events-none" size={20} />
                            </div>
                          </div>

                          <div className="grid grid-cols-2 gap-10">
                            <div className="space-y-4">
                              <div className="flex items-center gap-2 text-slate-400">
                                <Calendar size={14} />
                                <label className="text-[10px] font-black uppercase tracking-widest block">Invoice Date</label>
                              </div>
                              <input type="date" value={formData.date ? formData.date.split('T')[0] : ''} onChange={(e) => setFormData({...formData, date: e.target.value})} className="w-full border-2 border-slate-100 rounded-3xl px-8 py-5 text-lg font-bold focus:border-indigo-600 focus:ring-0 transition-all bg-slate-50 outline-none" />
                            </div>
                            <div className="space-y-4">
                              <div className="flex items-center gap-2 text-slate-400">
                                <Hash size={14} />
                                <label className="text-[10px] font-black uppercase tracking-widest block">Reference Number</label>
                              </div>
                              <input type="text" value={formData.reference || ''} onChange={(e) => setFormData({...formData, reference: e.target.value})} className="w-full border-2 border-slate-100 rounded-3xl px-8 py-5 text-lg font-bold focus:border-indigo-600 focus:ring-0 transition-all bg-slate-50 outline-none" placeholder="e.g. #INV-001" />
                            </div>
                          </div>

                          <div className="space-y-4">
                            <div className="flex items-center gap-2 text-slate-400">
                              <FileText size={14} />
                              <label className="text-[10px] font-black uppercase tracking-widest block">Description</label>
                            </div>
                            <div className="relative">
                              <input 
                                list="description-suggestions"
                                type="text" 
                                value={formData?.line_items?.[0]?.description || ''} 
                                onChange={(e) => {
                                  const currentLines = formData.line_items || [{description: '', unit_net: 0, vat_rate_id: 1, nominal_code_id: 5000}];
                                  const newLines = [{...currentLines[0], description: e.target.value}];
                                  setFormData({...formData, line_items: newLines});
                                }}
                                onBlur={(e) => {
                                  // 💡 IMMEDIATE LEARNING: Link this description to the supplier
                                  if (formData.supplier_id) {
                                    axios.post(`${API_BASE}/learn-supplier`, {
                                      supplier_id: formData.supplier_id,
                                      description: e.target.value
                                    }).catch(err => console.error("Immediate description learning failed", err));
                                  }
                                }}
                                className="w-full border-2 border-slate-100 rounded-3xl px-8 py-5 text-lg font-bold focus:border-indigo-600 focus:ring-0 transition-all bg-slate-50 outline-none"
                                placeholder="Categorization description..."
                              />
                              <datalist id="description-suggestions">
                                 {formData?.learned_description && <option value={formData.learned_description}>Learned Default</option>}
                                 {extractionResults[currentInvoice.id]?.line_items?.[0]?.description && (
                                    <option value={extractionResults[currentInvoice.id].line_items[0].description}>Extracted from Doc</option>
                                 )}
                              </datalist>
                            </div>
                          </div>
                          <div className="bg-amber-50 rounded-[3rem] p-8 text-slate-900 border border-amber-100 shadow-xl space-y-8 relative overflow-hidden">
                            <div className="absolute top-0 right-0 w-32 h-32 bg-amber-200/20 rounded-full -mr-16 -mt-16 blur-3xl"></div>
                            
                            {/* Middle Section: Nominal/Scheme on Left, Totals on Right */}
                            <div className="grid grid-cols-2 gap-x-12 gap-y-8 relative">
                              
                              {/* LEFT COLUMN: Categories */}
                              <div className="space-y-8">
                                  <div className="space-y-3">
                                    <label className="text-xs font-black uppercase tracking-widest text-amber-700 block opacity-80">Nominal Category</label>
                                    <div className="relative">
                                      <select 
                                        value={formData?.line_items?.[0]?.nominal_code_id || 5000} 
                                        onChange={(e) => {
                                          const nominalId = parseInt(e.target.value);
                                          const currentLines = formData.line_items || [{description: '', unit_net: 0, vat_rate_id: 1, nominal_code_id: 5000}];
                                          const newLines = [{...currentLines[0], nominal_code_id: nominalId}];
                                          setFormData({...formData, line_items: newLines});

                                          // 💡 IMMEDIATE LEARNING: Link this nominal code to the supplier
                                          if (formData.supplier_id) {
                                            axios.post(`${API_BASE}/learn-supplier`, {
                                              supplier_id: formData.supplier_id,
                                              nominal_id: nominalId
                                            }).catch(err => console.error("Immediate nominal learning failed", err));
                                          }
                                        }}
                                        className="w-full bg-white border border-amber-100 rounded-2xl pl-5 pr-12 py-4 text-lg font-bold text-slate-900 focus:ring-2 focus:ring-amber-400 outline-none appearance-none cursor-pointer shadow-sm"
                                      >
                                        {getFilteredNominals().map(n => <option key={n.id} value={n.id}>{n.code} - {n.name}</option>)}
                                      </select>
                                      <ChevronDown className="absolute right-5 top-5 text-amber-400 pointer-events-none" size={20} />
                                    </div>
                                  </div>

                                  <div className="space-y-3">
                                    <label className="text-xs font-black uppercase tracking-widest text-amber-700 block opacity-80">VAT Scheme</label>
                                    <div className="relative">
                                      <select 
                                        value={formData?.line_items?.[0]?.vat_rate_id || 1} 
                                        onChange={(e) => {
                                          const currentLines = formData.line_items || [{description: '', unit_net: 0, vat_rate_id: 1, nominal_code_id: 5000}];
                                          const newLines = [{...currentLines[0], vat_rate_id: parseInt(e.target.value)}];
                                          setFormData({...formData, line_items: newLines});
                                        }}
                                        className="w-full bg-white border border-amber-100 rounded-2xl pl-5 pr-12 py-4 text-lg font-bold text-slate-900 focus:ring-2 focus:ring-amber-400 outline-none appearance-none cursor-pointer shadow-sm"
                                      >
                                        {metadata.vat_rates.map(v => <option key={v.id} value={v.id}>{v.name} ({v.rate}%)</option>)}
                                      </select>
                                      <ChevronDown className="absolute right-5 top-5 text-amber-400 pointer-events-none" size={20} />
                                    </div>
                                  </div>

                                  <div className="space-y-3">
                                    <label className="text-xs font-black uppercase tracking-widest text-amber-700 block opacity-80">Currency</label>
                                    <div className="relative">
                                      <select 
                                        value={formData.currency_code} 
                                        onChange={(e) => setFormData({...formData, currency_code: e.target.value})} 
                                        className="w-full bg-white border border-amber-100 rounded-2xl pl-5 pr-12 py-4 text-lg font-bold text-slate-900 focus:ring-2 focus:ring-amber-400 outline-none appearance-none cursor-pointer shadow-sm"
                                      >
                                        <option value="GBP">GBP (£)</option>
                                        {formData.currency_code && formData.currency_code !== 'GBP' && !metadata.currencies.some(c => c.code === formData.currency_code) && (
                                          <option value={formData.currency_code}>{formData.currency_code}</option>
                                        )}
                                        {metadata.currencies.filter(c => c.code !== 'GBP').map(c => <option key={c.id} value={c.code}>{c.code} ({c.name})</option>)}
                                      </select>
                                      <ChevronDown className="absolute right-5 top-5 text-amber-400 pointer-events-none" size={20} />
                                    </div>
                                  </div>

                                  {(formData.currency_code || 'GBP').toUpperCase() !== 'GBP' && (
                                    <div className="space-y-3">
                                      <label className="text-xs font-black uppercase tracking-widest text-amber-700 block opacity-80">Exchange rate (per £1)</label>
                                      <input
                                        type="text"
                                        inputMode="decimal"
                                        value={formData.exchange_rate ?? ''}
                                        placeholder="Blank uses the ECB rate for the invoice date"
                                        onChange={(e) => {
                                          const val = e.target.value.replace(/[^0-9.]/g, '');
                                          setFormData({...formData, exchange_rate: val});
                                        }}
                                        className="w-full bg-white border border-amber-100 rounded-2xl px-5 py-4 text-lg font-bold text-slate-900 focus:ring-2 focus:ring-amber-400 outline-none shadow-sm"
                                      />
                                      <p className="text-xs font-semibold text-amber-800/80 leading-relaxed">
                                        Units of this currency for £1. USD 1.3123 means £1 = $1.3123. A number below 1, such as 0.762, is read as £ per foreign unit.
                                      </p>
                                    </div>
                                  )}
                              </div>

                              {/* RIGHT COLUMN: Summary Stacking */}
                              <div className="space-y-6">
                                  <div className="space-y-1">
                                    <div className="flex justify-between items-center">
                                      <label className="text-xs font-black uppercase tracking-widest text-amber-700 block opacity-80">Sub-Total (Net)</label>
                                      {(parseFloat(formData?.line_items?.[0]?.unit_net) === 0 || isNaN(parseFloat(formData?.line_items?.[0]?.unit_net))) && (
                                        <button onClick={() => handleCalc('net')} className="text-[10px] font-black text-indigo-600 uppercase tracking-widest hover:underline flex items-center gap-1">
                                          <RotateCcw size={10} /> Calc
                                        </button>
                                      )}
                                    </div>
                                    <div className="flex items-center gap-1 border-b border-amber-200 pb-1">
                                      <span className="text-lg font-bold text-amber-600">
                                        {formData.currency_code === 'USD' ? '$' : 
                                         formData.currency_code === 'EUR' ? '€' : 
                                         formData.currency_code === 'GBP' ? '£' : formData.currency_code}
                                      </span>
                                      <input 
                                        type="text" 
                                        value={formData?.line_items?.[0]?.unit_net ?? ''} 
                                        onChange={(e) => {
                                          const val = e.target.value.replace(/[^0-9.]/g, '');
                                          const currentLines = formData.line_items || [{description: '', unit_net: 0, vat_rate_id: 1, nominal_code_id: 5000}];
                                          const newLines = [{...currentLines[0], unit_net: val}];
                                          setFormData({...formData, line_items: newLines, net_total: val});
                                        }}
                                        onBlur={(e) => handleBlur('net', e.target.value)}
                                        className="w-full bg-transparent border-none p-0 text-2xl font-black text-slate-900 focus:ring-0 outline-none"
                                      />
                                    </div>
                                  </div>

                                  <div className="space-y-1">
                                    <div className="flex justify-between items-center">
                                      <label className="text-xs font-black uppercase tracking-widest text-amber-700 block opacity-80">VAT Amount</label>
                                      {(parseFloat(formData?.vat_total) === 0 || isNaN(parseFloat(formData?.vat_total))) && (
                                        <button onClick={() => handleCalc('vat')} className="text-[10px] font-black text-indigo-600 uppercase tracking-widest hover:underline flex items-center gap-1">
                                          <RotateCcw size={10} /> Calc
                                        </button>
                                      )}
                                    </div>
                                    <div className={`flex items-center gap-1 border-b pb-1 transition-colors ${isVatInvalid ? 'border-rose-500' : 'border-amber-200'}`}>
                                      <span className={`text-lg font-bold ${isVatInvalid ? 'text-rose-500' : 'text-amber-600'}`}>
                                        {formData.currency_code === 'USD' ? '$' : 
                                         formData.currency_code === 'EUR' ? '€' : 
                                         formData.currency_code === 'GBP' ? '£' : formData.currency_code}
                                      </span>
                                      <input 
                                        type="text" 
                                        value={formData?.vat_total ?? ''} 
                                        onChange={(e) => {
                                          const vatVal = e.target.value.replace(/[^0-9.]/g, '');
                                          setFormData({...formData, vat_total: vatVal});
                                        }}
                                        onBlur={(e) => handleBlur('vat', e.target.value)}
                                        className={`w-full bg-transparent border-none p-0 text-2xl font-black focus:ring-0 outline-none transition-colors ${isVatInvalid ? 'text-rose-600' : 'text-slate-900'}`}
                                      />
                                  </div>
                                </div>

                                  <div className="space-y-1 pt-2">
                                    <div className="flex justify-between items-center">
                                      <div className={`flex items-center gap-2 transition-colors ${isTotalInvalid ? 'text-rose-600' : 'text-amber-700'}`}>
                                        <ShieldCheck size={14} className={isTotalInvalid ? 'animate-pulse' : ''} />
                                        <label className="text-xs font-black uppercase tracking-widest block leading-none">Total</label>
                                      </div>
                                      {(parseFloat(formData?.total) === 0 || isNaN(parseFloat(formData?.total))) && (
                                        <button onClick={() => handleCalc('total')} className="text-[10px] font-black text-indigo-600 uppercase tracking-widest hover:underline flex items-center gap-1">
                                          <RotateCcw size={10} /> Calc
                                        </button>
                                      )}
                                    </div>
                                    <div className={`flex items-center gap-1 border-b pb-1 transition-colors ${isTotalInvalid ? 'border-rose-500' : 'border-transparent'}`}>
                                      <span className={`text-lg font-bold ${isTotalInvalid ? 'text-rose-500' : 'text-amber-600'}`}>
                                        {formData.currency_code === 'USD' ? '$' : 
                                         formData.currency_code === 'EUR' ? '€' : 
                                         formData.currency_code === 'GBP' ? '£' : formData.currency_code}
                                      </span>
                                      <input 
                                        type="text" 
                                        value={formData?.total ?? ''} 
                                        onChange={(e) => {
                                            const tot = e.target.value.replace(/[^0-9.]/g, '');
                                            setFormData({...formData, total: tot});
                                        }}
                                        onBlur={(e) => handleBlur('total', e.target.value)}
                                        className={`w-full bg-transparent border-none p-0 text-2xl font-black focus:ring-0 outline-none placeholder-amber-200 transition-colors ${isTotalInvalid ? 'text-rose-600' : 'text-slate-900'}`}
                                        placeholder="0.00"
                                      />
                                    </div>
                                  </div>
                              </div>
                            </div>
                          </div>

                          <div className="pt-4 flex flex-col items-center gap-4 border-t border-slate-50 mt-4">
                            <div className="w-full flex items-center justify-between px-2 text-[10px] font-black uppercase tracking-widest text-slate-400">
                                <div className="flex items-center gap-2">
                                  <Zap size={14} className="text-indigo-500" />
                                  <span>Model: <span className="text-slate-900">{formData.model_used || 'Auto'}</span></span>
                                </div>
                                <div className="flex items-center gap-3">
                                   <select 
                                      value={selectedModelForReprocess}
                                      onChange={(e) => setSelectedModelForReprocess(parseInt(e.target.value))}
                                      className="bg-transparent border-none outline-none text-indigo-600 cursor-pointer font-black"
                                   >
                                      <option value="0">Default Model</option>
                                      {aiModels.map(m => <option key={m.id} value={m.id}>{m.modelName}</option>)}
                                   </select>
                                   <button 
                                      onClick={() => addToExtractionQueue(currentInvoice, selectedModelForReprocess, true)}
                                      className="flex items-center gap-1.5 hover:text-indigo-600 transition-colors"
                                   >
                                      <RotateCcw size={14} /> Reprocess
                                   </button>
                                </div>
                            </div>
                            {formData?._stats?.processing_time && (
                              <div className="flex items-center gap-6 text-[10px] font-black uppercase tracking-widest text-slate-400">
                                 <div className="flex items-center gap-1.5">
                                    <Clock size={14} className="text-slate-300" />
                                    <span>{formData._stats.processing_time}s</span>
                                 </div>
                                 <div className="flex items-center gap-1.5">
                                    <Zap size={14} className="text-slate-300" />
                                    <span>{formData._stats.input_tokens + formData._stats.output_tokens} tokens</span>
                                 </div>
                              </div>
                            )}
                            <button 
                              onClick={handlePost} 
                              disabled={loading || isTotalInvalid} 
                              className={`w-full text-white font-black py-8 rounded-[2.5rem] shadow-[0_20px_50px_rgba(79,70,229,0.3)] transform active:scale-[0.98] transition-all flex items-center justify-center gap-4 disabled:opacity-50 text-2xl group ${isTotalInvalid ? 'bg-slate-400 cursor-not-allowed shadow-none' : 'bg-indigo-600 hover:bg-indigo-700'}`}
                            >                              {loading ? <Loader2 className="animate-spin" size={32} /> : <CheckCircle size={32} className="group-hover:scale-110 transition-transform" />}
                              {isTotalInvalid ? 'Balance Inconsistent' : 'Approve & Post to KashFlow'}
                            </button>
                          </div>
                        </div>
                      );
                  })()
                   : (
                    <div className="flex-1 flex flex-col items-center justify-center p-20 text-center space-y-8">
                      <div className="relative">
                        <div className="w-24 h-24 border-8 border-slate-50 border-t-indigo-600 rounded-full animate-spin"></div>
                        <Zap className="absolute inset-0 m-auto text-indigo-600 fill-current" size={32} />
                      </div>
                      <div>
                        <h4 className="text-2xl font-black text-slate-900 tracking-tight">AI Engine Processing</h4>
                        <p className="text-sm font-bold text-slate-400 mt-3 uppercase tracking-[0.2em] leading-relaxed">Analyzing document structure and<br />extracting financial entities...</p>
                      </div>
                    </div>
                  )}
                </div>
              </div>
            ) : (
              <div className="flex-1 flex flex-col items-center justify-center text-center p-20 bg-slate-50/50 relative">
                <div className="relative flex flex-col items-center">
                  <div className="mb-8">
                     <img src={appLogo} alt="Super Simple Receipts" className="h-32 w-auto object-contain opacity-90" />
                  </div>
                  <h2 className="text-6xl font-black text-slate-900 italic tracking-tighter">Ready for Action.</h2>
                  <p className="text-slate-400 mt-8 max-w-md mx-auto text-xl font-semibold leading-relaxed">Select a pending receipt from your inbox above to start the extraction process.</p>
                </div>
              </div>
            )}
          </main>
        </>
      )}

      {/* NEW SUPPLIER DIALOG (MODAL) */}
      {showSupplierModal && (
        <div className="fixed inset-0 bg-slate-900/60 backdrop-blur-sm z-[100] flex items-center justify-center p-6">
           <div className="bg-white rounded-[3rem] shadow-2xl max-w-2xl w-full p-12 animate-in zoom-in-95 duration-200">
              <div className="flex justify-between items-start mb-10">
                <div>
                  <h3 className="text-3xl font-black text-slate-900 leading-tight mb-2">Create New Supplier</h3>
                  <p className="text-sm font-bold text-slate-400 uppercase tracking-widest">KashFlow Account Setup</p>
                </div>
                {loading && (
                  <div className="flex items-center gap-3 bg-emerald-50 px-4 py-2 rounded-xl border border-emerald-100">
                    <Loader2 className="animate-spin text-emerald-600" size={18} />
                    <span className="text-[10px] font-black text-emerald-600 uppercase">Deep Scanning...</span>
                  </div>
                )}
              </div>
              
              <div className="grid grid-cols-2 gap-8">
                 <div className="space-y-3 col-span-2">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Supplier Name</label>
                    <input 
                      type="text"
                      value={newSupplierData.name}
                      onChange={(e) => setNewSupplierModalData({...newSupplierData, name: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                    />
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Unique Supplier Code</label>
                    <input 
                      type="text"
                      maxLength={12}
                      value={newSupplierData.code}
                      onChange={(e) => setNewSupplierModalData({...newSupplierData, code: e.target.value.toUpperCase().replace(/\s/g, '')})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="e.g. ACME01"
                    />
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Default Currency</label>
                    <div className="relative">
                      <select 
                        value={newSupplierData.currency_id} 
                        onChange={(e) => setNewSupplierModalData({...newSupplierData, currency_id: parseInt(e.target.value)})} 
                        className="w-full border-2 border-slate-100 rounded-3xl pl-6 pr-12 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50 appearance-none cursor-pointer"
                      >
                        <option value="0">GBP (£)</option>
                        {metadata.currencies.filter(c => c.code !== 'GBP').map(c => <option key={c.id} value={c.id}>{c.code} ({c.name})</option>)}
                      </select>
                      <ChevronDown className="absolute right-5 top-5 text-slate-400 pointer-events-none" size={20} />
                    </div>
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Default Nominal Category</label>
                    <div className="relative">
                      <select 
                        value={newSupplierData.nominal_id} 
                        onChange={(e) => setNewSupplierModalData({...newSupplierData, nominal_id: parseInt(e.target.value)})} 
                        className="w-full border-2 border-slate-100 rounded-3xl pl-6 pr-12 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50 appearance-none cursor-pointer"
                      >
                        {getFilteredNominals().map(n => <option key={n.id} value={n.id}>{n.code} - {n.name}</option>)}
                      </select>
                      <ChevronDown className="absolute right-5 top-5 text-slate-400 pointer-events-none" size={20} />
                    </div>
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">VAT Number</label>
                    <input 
                      type="text"
                      value={newSupplierData.vat}
                      onChange={(e) => setNewSupplierModalData({...newSupplierData, vat: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-8 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="Optional"
                    />
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Telephone</label>
                    <input 
                      type="text"
                      value={newSupplierData.telephone}
                      onChange={(e) => setNewSupplierModalData({...newSupplierData, telephone: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-8 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="Contact number"
                    />
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Email Address</label>
                    <input 
                      type="email"
                      value={newSupplierData.email}
                      onChange={(e) => setNewSupplierModalData({...newSupplierData, email: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="billing@company.com"
                    />
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Website</label>
                    <input 
                      type="text"
                      value={newSupplierData.website}
                      onChange={(e) => setNewSupplierModalData({...newSupplierData, website: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="www.company.com"
                    />
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Street Address</label>
                    <input 
                      type="text"
                      value={newSupplierData.address}
                      onChange={(e) => setNewSupplierModalData({...newSupplierData, address: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="Address Line 1"
                    />
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">PostCode</label>
                    <input 
                      type="text"
                      value={newSupplierData.postcode}
                      onChange={(e) => setNewSupplierModalData({...newSupplierData, postcode: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="ZIP / PostCode"
                    />
                 </div>
              </div>
              
              {supplierModalError && (
                <div className="mb-8 flex items-start gap-3 rounded-2xl border border-rose-200 bg-rose-50 px-5 py-4 text-sm font-bold text-rose-700">
                  <AlertCircle size={18} className="mt-0.5 shrink-0" />
                  <span className="normal-case tracking-normal">{supplierModalError}</span>
                </div>
              )}

              <div className="mt-12 flex gap-4">
                 <button onClick={() => { setSupplierModalError(null); setShowSupplierModal(false); }} className="flex-1 py-4 bg-slate-100 text-slate-600 rounded-2xl font-black text-xs uppercase tracking-widest hover:bg-slate-200 transition-all">Cancel</button>
                 <button onClick={createNewSupplier} disabled={loading} className="flex-2 py-4 bg-indigo-600 text-white rounded-2xl font-black text-xs uppercase tracking-widest shadow-xl shadow-indigo-100 hover:bg-indigo-700 transition-all flex items-center justify-center gap-2 disabled:opacity-60">
                    {loading ? <Loader2 size={16} className="animate-spin" /> : <Save size={16} />}
                    Create Supplier
                 </button>
              </div>
           </div>
        </div>
      )}

      {/* ADD/EDIT AI MODEL MODAL */}
      {showAddModel && (
        <div className="fixed inset-0 bg-slate-900/60 backdrop-blur-sm z-[100] flex items-center justify-center p-6">
           <div className="bg-white rounded-[3rem] shadow-2xl max-w-2xl w-full p-12 animate-in zoom-in-95 duration-200">
              <div className="flex justify-between items-start mb-10">
                <div>
                  <h3 className="text-3xl font-black text-slate-900 leading-tight mb-2">{editingModel?.id ? 'Edit' : 'Add'} AI Model</h3>
                  <p className="text-sm font-bold text-slate-400 uppercase tracking-widest">Configuration & API Access</p>
                </div>
              </div>
              
              <div className="grid grid-cols-2 gap-8">
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Provider Name</label>
                    <input 
                      type="text"
                      value={editingModel.providerName}
                      onChange={(e) => setEditingModel({...editingModel, providerName: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="e.g. Google, X.AI, OpenAI"
                    />
                 </div>
                 <div className="space-y-3">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Model Name</label>
                    <input 
                      type="text"
                      value={editingModel.modelName}
                      onChange={(e) => setEditingModel({...editingModel, modelName: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="e.g. gemini-1.5-flash, grok-4.3"
                    />
                 </div>
                 <div className="space-y-3 col-span-2">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">Host URL</label>
                    <input 
                      type="text"
                      value={editingModel.hostUrl}
                      onChange={(e) => setEditingModel({...editingModel, hostUrl: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder="https://api.x.ai or https://generativelanguage.googleapis.com"
                    />
                 </div>
                 <div className="space-y-3 col-span-2">
                    <label className="text-[10px] font-black uppercase tracking-widest text-indigo-600 block">API Key</label>
                    <input 
                      type="password"
                      value={editingModel.apiKey}
                      onChange={(e) => setEditingModel({...editingModel, apiKey: e.target.value})}
                      className="w-full border-2 border-slate-100 rounded-3xl px-6 py-4 text-lg font-bold focus:border-indigo-600 focus:ring-0 outline-none bg-slate-50"
                      placeholder={editingModel?.id ? "Leave blank to keep the saved key" : "••••••••••••••••"}
                    />
                 </div>
                 
                 <div className="col-span-2 flex gap-8">
                   <label className="flex items-center gap-3 cursor-pointer">
                      <input 
                        type="checkbox" 
                        checked={editingModel.isDefault}
                        onChange={(e) => setEditingModel({...editingModel, isDefault: e.target.checked})}
                        className="w-5 h-5 rounded border-slate-300 text-indigo-600 focus:ring-indigo-500"
                      />
                      <span className="text-xs font-black uppercase tracking-widest text-slate-700">Set as Default Model</span>
                   </label>
                   <label className="flex items-center gap-3 cursor-pointer">
                      <input 
                        type="checkbox" 
                        checked={editingModel.useReasoning}
                        onChange={(e) => setEditingModel({...editingModel, useReasoning: e.target.checked})}
                        className="w-5 h-5 rounded border-slate-300 text-indigo-600 focus:ring-indigo-500"
                      />
                      <span className="text-xs font-black uppercase tracking-widest text-slate-700">Reasoning Enabled (Grok-4.3)</span>
                   </label>
                 </div>
              </div>
              
              <div className="mt-12 flex gap-4">
                 <button onClick={() => setShowAddModel(false)} className="flex-1 py-4 bg-slate-100 text-slate-600 rounded-2xl font-black text-xs uppercase tracking-widest hover:bg-slate-200 transition-all">Cancel</button>
                 <button onClick={() => saveAiModel(editingModel)} className="flex-2 py-4 bg-indigo-600 text-white rounded-2xl font-black text-xs uppercase tracking-widest shadow-xl shadow-indigo-100 hover:bg-indigo-700 transition-all flex items-center justify-center gap-2">
                    <Save size={16} /> Save Configuration
                 </button>
              </div>
           </div>
        </div>
      )}

      {/* STATUS SYSTEM */}
      {status && status.message && (
        <div className={`fixed bottom-10 left-1/2 -translate-x-1/2 max-w-3xl px-10 py-5 flex items-center gap-6 text-sm font-black uppercase tracking-widest z-[200] rounded-[2rem] shadow-2xl border ${status.type === 'success' ? 'bg-emerald-600 text-white border-emerald-400' : 'bg-rose-600 text-white border-rose-400'} animate-in slide-in-from-bottom-10 fade-in transition-all duration-300 ${isFading ? 'opacity-0 translate-y-10 scale-95' : 'opacity-100 scale-100'}`}>
          <div className="flex items-center gap-4">
            {status.type === 'success' ? <CheckCircle size={24} /> : <AlertCircle size={24} />}
            <span className="normal-case tracking-normal">{status.message}</span>
          </div>
          {status.type === 'error' && (
            <button
              type="button"
              onClick={() => { setStatus(null); setIsFading(false); }}
              className="p-1 rounded-full hover:bg-white/20"
              title="Dismiss"
            >
              <X size={18} />
            </button>
          )}
        </div>
      )}
    </div>
  );
}

export default App;
