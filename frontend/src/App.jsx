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
  Trash2, ChevronDown
} from 'lucide-react';

const API_BASE = '/api/receipts';
axios.defaults.timeout = 60000; // 60 seconds for AI tasks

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
      const fadeTimer = setTimeout(() => {
        setIsFading(true);
      }, 2700); // Start fade slightly before removal

      const removeTimer = setTimeout(() => {
        setStatus(null);
        setIsFading(false);
      }, 3000);

      return () => {
        clearTimeout(fadeTimer);
        clearTimeout(removeTimer);
      };
    }
  }, [status]);
  const [showSettings, setShowSettings] = useState(false);
  const [showLog, setShowLog] = useState(false);
  const [showMenu, setShowMenu] = useState(false);
  const [logData, setLogData] = useState([]);
  const [copied, setCopied] = useState(false);
  
  // New Supplier Dialog State
  const [showSupplierModal, setShowSupplierModal] = useState(false);
  const [newSupplierData, setNewSupplierModalData] = useState({ 
    name: '', code: '', vat: '', email: '', address: '',
    website: '', telephone: '', postcode: '', currency_id: 0, nominal_id: 5000
  });

  const [prompts, setPrompts] = useState([
    { field_key: "supplier_name", field_label: "Supplier Name", prompt: "Find the name of the company that issued this receipt. Return just the name." },
    { field_key: "supplier_vat", field_label: "Supplier VAT Number", prompt: "Find the supplier's VAT registration number if present." },
    { field_key: "supplier_email", field_label: "Supplier Email", prompt: "Find the supplier's contact or billing email address if present." },
    { field_key: "supplier_website", field_label: "Supplier Website", prompt: "Find the supplier's website URL if present." },
    { field_key: "supplier_telephone", field_label: "Supplier Telephone", prompt: "Find the supplier's contact telephone number." },
    { field_key: "supplier_address", field_label: "Supplier Address", prompt: "Find the supplier's physical business address (Street/Town)." },
    { field_key: "supplier_postcode", field_label: "Supplier PostCode", prompt: "Find the supplier's postal code or zip code." },
    { field_key: "date", field_label: "Invoice Date", prompt: "Find the invoice or receipt date. Return in YYYY-MM-DD format." },
    { field_key: "reference", field_label: "Reference Number", prompt: "Find the invoice number, reference number or order ID." },
    { field_key: "description", field_label: "Description", prompt: "Describe the main items or services on this receipt in one short sentence." },
    { field_key: "net_total", field_label: "Net Amount", prompt: "Find the subtotal or net amount before tax. Return as a number." },
    { field_key: "vat_total", field_label: "VAT Amount", prompt: "Find the total VAT (tax) amount. Return as a number." },
    { field_key: "total", field_label: "Grand Total", prompt: "Find the grand total amount including tax. Return as a number." },
    { field_key: "currency_code", field_label: "Currency", prompt: "Find the 3-letter ISO currency code (e.g. GBP, USD, EUR)." },
    { field_key: "exchange_rate", field_label: "Exchange Rate", prompt: "If the receipt is not in GBP, find the exchange rate if mentioned, otherwise return 1.0." },
    { field_key: "nominal_code_id", field_label: "Nominal Category", prompt: "Based on the items, which accounting category fits best from the provided list?" },
    { field_key: "purchase_range_start", field_label: "Purchase Range Start", prompt: "5000" },
    { field_key: "purchase_range_end", field_label: "Purchase Range End", prompt: "10000" }
  ]);
  
  // Background processing state
  const [extractionResults, setExtractionResults] = useState({}); // id -> data
  const [processingIds, setProcessingIds] = useState(new Set());
  const processingRef = useRef(new Set());
  const fileInputRef = useRef(null);

  const defaultLayoutPluginInstance = defaultLayoutPlugin();

  useEffect(() => {
    fetchMetadata();
    fetchInbox(); // Fetch persisted inbox on load
    fetchPrompts();
  }, []);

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

  // Watch for when currentInvoice changes
  useEffect(() => {
    console.log("Current Invoice ID:", currentInvoice?.id);
    if (currentInvoice) {
      const result = extractionResults[currentInvoice.id];
      if (result?.is_duplicate) {
         // SILENT AUTO-DELETE for duplicates when selected
         setEmails(prev => prev.filter(e => e.id !== currentInvoice.id));
         setCurrentInvoice(null);
         const newResults = { ...extractionResults };
         delete newResults[currentInvoice.id];
         setExtractionResults(newResults);
         return;
      }

      if (result) {
        console.log("Found result for ID:", currentInvoice.id);
        let data = { ...result };
        
        // MAGIC SUPPLIER MATCHING: If ID is missing but name is present, try to find a fuzzy match
        if (!data.supplier_id && data.supplier_name) {
          const match = fuzzyMatchSupplier(data.supplier_name);
          if (match) {
            data.supplier_id = match.id;
            // Also apply learned defaults if they aren't already set in the AI data
            if (match.nominal_id && data.line_items?.[0]) {
              data.line_items[0].nominal_code_id = match.nominal_id;
            }
            if (match.default_description) {
              data.learned_description = match.default_description;
              // If AI gave a generic description, prefer the learned one
              if (data.line_items?.[0] && (!data.line_items[0].description || data.line_items[0].description === 'Total Amount')) {
                 data.line_items[0].description = match.default_description;
              }
            }
          }
        }

        // MAGIC VAT MATCHING: If rate is default but numbers match a specific rate, auto-select it
        if (metadata.vat_rates.length > 0 && data.line_items?.[0]) {
          const net = parseFloat(data.line_items[0].unit_net) || 0;
          const vat = parseFloat(data.vat_total) || 0;
          
          if (net > 0 && vat > 0) {
            const currentRate = metadata.vat_rates.find(v => v.id === data.line_items[0].vat_rate_id)?.rate || 0;
            const expectedVatAtCurrent = Math.round(net * (currentRate / 100) * 100) / 100;
            
            // If current rate doesn't match but another might
            if (Math.abs(expectedVatAtCurrent - vat) > 0.011) {
              const matchingRate = metadata.vat_rates.find(v => {
                const expected = Math.round(net * (v.rate / 100) * 100) / 100;
                return Math.abs(expected - vat) <= 0.011;
              });
              if (matchingRate) {
                data.line_items[0].vat_rate_id = matchingRate.id;
              }
            }
          }
        }
        setFormData(data);
      } else {
        console.log("No result yet for ID:", currentInvoice.id, "ExtractionResults keys:", Object.keys(extractionResults));
        setFormData(null);
      }
    } else {
      setFormData(null);
    }
  }, [currentInvoice, extractionResults, metadata.vat_rates, metadata.suppliers]);

  // Failsafe: If currentInvoice is selected but no result exists, start extraction
  useEffect(() => {
    if (currentInvoice && !extractionResults[currentInvoice.id] && !processingRef.current.has(currentInvoice.id)) {
      startBackgroundExtraction(currentInvoice);
    }
  }, [currentInvoice, extractionResults]);

  const handleCopyEmail = () => {
    navigator.clipboard.writeText("receipts@supersimple.ai");
    setCopied(true);
    setTimeout(() => setCopied(false), 2000);
  };

  const formatExtractedData = (data) => {
    if (!data) return data;
    // Deep copy to avoid mutating cache
    const formatted = {
      ...data,
      line_items: data.line_items ? data.line_items.map(li => ({ ...li })) : []
    };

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
      setExtractionResults(prev => ({ ...prev, ...cachedResults }));
      
      res.data.forEach(invoice => {
        if (!cachedResults[invoice.id]) {
           startBackgroundExtraction(invoice);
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
      
      const cachedResults = {};
      res.data.forEach(item => {
        if (item.extracted_data) {
           cachedResults[item.id] = {
              ...formatExtractedData(item.extracted_data),
              inbox_id: item.id
           };
        }
      });
      setExtractionResults(prev => ({ ...prev, ...cachedResults }));

      res.data.forEach(invoice => {
        if (!cachedResults[invoice.id]) {
           startBackgroundExtraction(invoice);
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

  const fetchLog = async () => {
    try {
      const res = await axios.get(`${API_BASE}/log`);
      setLogData(res.data);
    } catch (err) {
      console.error("Failed to fetch log", err);
    }
  };

  const startBackgroundExtraction = async (invoice) => {
    if (extractionResults[invoice.id] || processingRef.current.has(invoice.id)) return;

    processingRef.current.add(invoice.id);
    setProcessingIds(new Set(processingRef.current));

    try {
      const res = await axios.post(`${API_BASE}/analyze`, invoice);
      if (res.data.error) {
        setExtractionResults(prev => ({ ...prev, [invoice.id]: { error: res.data.error } }));
      } else {
        // Backend returns flattened normalized data
        const processedData = {
          ...formatExtractedData(res.data),
          inbox_id: res.data.id
        };
        setExtractionResults(prev => ({ ...prev, [invoice.id]: processedData }));
      }
    } catch (err) {
      console.error(`Extraction failed for ${invoice.id}`, err);
      setExtractionResults(prev => ({ ...prev, [invoice.id]: { error: "Network Error" } }));
    } finally {
      processingRef.current.delete(invoice.id);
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
             const formatted = formatExtractedData(res.data);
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
      setShowSupplierModal(false);
      setStatus({ type: 'success', message: `Supplier '${res.data.name}' created!` });
    } catch (err) {
      setStatus({ type: 'error', message: 'Failed to create supplier.' });
    }
    setLoading(false);
  };

  const handlePost = async () => {
    setLoading(true);
    try {
      const payload = {
        invoice: {
          supplier_id: formData.supplier_id,
          date: formData.date,
          reference: formData.reference,
          currency_code: formData.currency_code || 'GBP',
          exchange_rate: formData.exchange_rate || 1.0,
          lines: formData.line_items.map(l => ({
            ...l,
            quantity: l.quantity || 1,
            unit_net: l.unit_net || 0,
            vat_rate_id: l.vat_rate_id || 1,
            nominal_code_id: l.nominal_code_id || 5000
          }))
        },
        file_hash: formData.file_hash,
        filename: formData.filename,
        file_base64: formData.file_base64,
        inbox_id: formData.inbox_id
      };
      await axios.post(`${API_BASE}/confirm`, payload);
      setStatus({ type: 'success', message: 'Receipt posted to KashFlow.' });
      
      const remainingEmails = emails.filter(e => e.id !== currentInvoice.id);
      setEmails(remainingEmails);
      setCurrentInvoice(null);
      setFormData(null);
      
      const newResults = { ...extractionResults };
      delete newResults[currentInvoice.id];
      setExtractionResults(newResults);
    } catch (err) {
      setStatus({ type: 'error', message: 'Failed to post.' });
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
            <div className="flex items-center gap-2 bg-emerald-50 text-emerald-700 px-3 py-1.5 rounded-full border border-emerald-100/50">
               <div className="w-2 h-2 rounded-full bg-emerald-500 animate-pulse"></div>
               <span className="text-xs font-bold tracking-tight">Active Sync</span>
            </div>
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
                    setShowMenu(false);
                  }}
                  className="w-full flex items-center gap-3 px-4 py-3 hover:bg-slate-50 rounded-xl transition-colors text-left"
                >
                  <div className="w-8 h-8 bg-indigo-50 text-indigo-600 rounded-lg flex items-center justify-center">
                    <SettingsIcon size={18} />
                  </div>
                  <span className="text-sm font-bold text-slate-700">AI Settings</span>
                </button>
                <button 
                  onClick={() => {
                    setShowLog(true);
                    setShowSettings(false);
                    setShowMenu(false);
                    fetchLog();
                  }}
                  className="w-full flex items-center gap-3 px-4 py-3 hover:bg-slate-50 rounded-xl transition-colors text-left"
                >
                  <div className="w-8 h-8 bg-emerald-50 text-emerald-600 rounded-lg flex items-center justify-center">
                    <Clock size={18} />
                  </div>
                  <span className="text-sm font-bold text-slate-700">Submission Log</span>
                </button>
              </div>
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
                   <h2 className="text-3xl font-black text-slate-900 leading-tight">AI Configuration</h2>
                   <p className="text-slate-400 font-bold uppercase tracking-[0.2em] text-[10px] mt-2">Custom Extraction Instructions</p>
                </div>
                <button onClick={() => setShowSettings(false)} className="p-2 bg-slate-100 text-slate-600 rounded-xl hover:bg-slate-200 transition-colors">
                   <X size={20} />
                </button>
             </div>

             <div className="bg-indigo-50 border border-indigo-100 rounded-3xl p-8 mb-10 flex items-center justify-between shadow-sm">
                <div className="flex items-center gap-4">
                  <div className="w-12 h-12 bg-white rounded-2xl flex items-center justify-center text-indigo-600 shadow-sm border border-indigo-100">
                    <Hash size={24} />
                  </div>
                  <div>
                    <h3 className="text-lg font-black text-slate-900">Purchase Nominal Range</h3>
                    <p className="text-xs font-bold text-slate-400 uppercase tracking-widest mt-0.5">Filter for identifying expense accounts</p>
                  </div>
                </div>
                <div className="flex items-center gap-4 bg-white px-6 py-3 rounded-2xl border border-indigo-100/50 shadow-inner">
                  <input 
                    type="number"
                    className="w-24 text-center text-lg font-black text-indigo-600 outline-none bg-transparent"
                    value={prompts.find(p => p.field_key === 'purchase_range_start')?.prompt || '5000'}
                    onChange={(e) => handlePromptChange('purchase_range_start', e.target.value)}
                    onBlur={(e) => updatePrompt('purchase_range_start', e.target.value)}
                  />
                  <span className="text-xs font-black text-slate-300 uppercase tracking-widest">to</span>
                  <input 
                    type="number"
                    className="w-24 text-center text-lg font-black text-indigo-600 outline-none bg-transparent"
                    value={prompts.find(p => p.field_key === 'purchase_range_end')?.prompt || '10000'}
                    onChange={(e) => handlePromptChange('purchase_range_end', e.target.value)}
                    onBlur={(e) => updatePrompt('purchase_range_end', e.target.value)}
                  />
                </div>
             </div>

             <div className="bg-white border border-slate-200 rounded-2xl overflow-hidden shadow-sm">
                <div className="grid grid-cols-[200px_1fr] bg-slate-50 border-b border-slate-200 px-6 py-3">
                   <div className="text-[9px] font-black uppercase tracking-widest text-slate-400">KashFlow Field</div>
                   <div className="text-[9px] font-black uppercase tracking-widest text-slate-400">AI Extraction Instruction (LLM Prompt)</div>
                </div>
                <div className="divide-y divide-slate-100">
                  {prompts.filter(p => !p.field_key.startsWith('purchase_range')).map((p) => (
                    <div key={p.field_key} className="grid grid-cols-[200px_1fr] items-center hover:bg-slate-50/50 transition-colors group">
                       <div className="px-6 py-3 border-r border-slate-100">
                          <h3 className="text-xs font-black text-slate-800">{p.field_label}</h3>
                          <code className="text-[8px] font-bold text-slate-400 uppercase tracking-tighter mt-0.5 block">id: {p.field_key}</code>
                       </div>
                       <div className="px-6 py-2 relative">
                          <textarea 
                             className="w-full bg-transparent border-none rounded-lg p-1.5 text-xs font-medium text-slate-500 focus:ring-1 focus:ring-indigo-500/20 transition-all outline-none leading-normal resize-none group-hover:text-slate-900"
                             rows="1"
                             value={p.prompt}
                             onChange={(e) => handlePromptChange(p.field_key, e.target.value)}
                             onBlur={(e) => updatePrompt(p.field_key, e.target.value)}
                          />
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
      ) : showLog ? (
        <main className="flex-1 overflow-y-auto p-12 bg-white">
          <div className="max-w-4xl mx-auto">
             <div className="flex items-center justify-between mb-12">
                <div>
                   <h2 className="text-3xl font-black text-slate-900 leading-tight">Submission Log</h2>
                   <p className="text-slate-400 font-bold uppercase tracking-[0.2em] text-[10px] mt-2">History of KashFlow Exports</p>
                </div>
                <button onClick={() => setShowLog(false)} className="p-2 bg-slate-100 text-slate-600 rounded-xl hover:bg-slate-200 transition-colors">
                   <X size={20} />
                </button>
             </div>

             <div className="space-y-6">
                {logData.length === 0 ? (
                  <div className="py-20 text-center bg-slate-50 rounded-[3rem] border-2 border-dashed border-slate-200">
                    <p className="text-slate-400 font-bold uppercase tracking-widest">No submissions recorded yet.</p>
                  </div>
                ) : (
                  logData.map((log, idx) => (
                    <div key={log.hash} className="bg-white border border-slate-100 rounded-3xl p-6 shadow-sm hover:shadow-md transition-all flex items-center justify-between group">
                       <div className="flex items-center gap-5">
                          <div className="w-12 h-12 bg-emerald-50 text-emerald-600 rounded-2xl flex items-center justify-center">
                             <CheckCircle size={24} />
                          </div>
                          <div>
                             <h3 className="text-base font-black text-slate-800">{log.filename}</h3>
                             <div className="flex items-center gap-3 mt-1">
                                <code className="text-[10px] font-bold text-slate-300 uppercase tracking-tighter">Hash: {log.hash.substring(0, 16)}...</code>
                                <div className="w-1 h-1 bg-slate-200 rounded-full"></div>
                                <span className="text-[10px] font-black text-slate-400 uppercase tracking-widest">Receipt ID: #{log.receipt_id}</span>
                             </div>
                          </div>
                       </div>
                       <div className="text-right">
                          <p className="text-sm font-black text-slate-900">{new Date(log.date).toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' })}</p>
                          <p className="text-[10px] font-bold text-slate-400 uppercase tracking-widest mt-1">{new Date(log.date).toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' })}</p>
                       </div>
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
                  <div className="pt-4 pb-4 px-12 border-b border-slate-50 flex items-center justify-between">
                    <div className="flex items-center">
                      <img 
                        src="https://www.charteredaccountantschichester.com/wp-content/uploads/kashflow-logo-normal-color-1.jpg" 
                        alt="KashFlow" 
                        className="h-11 w-auto"
                      />
                    </div>
                    {processingIds.has(currentInvoice.id) && (
                      <div className="flex items-center gap-3 bg-indigo-50 px-5 py-3 rounded-2xl border border-indigo-100">
                        <Loader2 className="animate-spin text-indigo-600" size={24} />
                        <span className="text-xs font-black text-indigo-600 uppercase tracking-widest">AI Extraction Active</span>
                      </div>
                    )}
                  </div>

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
                                          const currentLines = formData.line_items || [{description: '', unit_net: 0, vat_rate_id: 1, nominal_code_id: 5000}];
                                          const newLines = [{...currentLines[0], nominal_code_id: parseInt(e.target.value)}];
                                          setFormData({...formData, line_items: newLines});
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
                                        {metadata.currencies.filter(c => c.code !== 'GBP').map(c => <option key={c.id} value={c.code}>{c.code} ({c.name})</option>)}
                                      </select>
                                      <ChevronDown className="absolute right-5 top-5 text-amber-400 pointer-events-none" size={20} />
                                    </div>
                                  </div>
                              </div>

                              {/* RIGHT COLUMN: Summary Stacking */}
                              <div className="space-y-6">
                                  <div className="space-y-1">
                                    <label className="text-xs font-black uppercase tracking-widest text-amber-700 block opacity-80">Sub-Total (Net)</label>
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
                                    <label className="text-xs font-black uppercase tracking-widest text-amber-700 block opacity-80">VAT Amount</label>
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
                                    <div className={`flex items-center gap-2 transition-colors ${isTotalInvalid ? 'text-rose-600' : 'text-amber-700'}`}>
                                      <ShieldCheck size={14} className={isTotalInvalid ? 'animate-pulse' : ''} />
                                      <label className="text-xs font-black uppercase tracking-widest block leading-none">Total</label>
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

                          <div className="pt-4 flex flex-col items-center gap-4">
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
                            )}                            <button 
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
              
              <div className="mt-12 flex gap-4">
                 <button onClick={() => setShowSupplierModal(false)} className="flex-1 py-4 bg-slate-100 text-slate-600 rounded-2xl font-black text-xs uppercase tracking-widest hover:bg-slate-200 transition-all">Cancel</button>
                 <button onClick={createNewSupplier} className="flex-2 py-4 bg-indigo-600 text-white rounded-2xl font-black text-xs uppercase tracking-widest shadow-xl shadow-indigo-100 hover:bg-indigo-700 transition-all flex items-center justify-center gap-2">
                    {loading ? <Loader2 size={16} className="animate-spin" /> : <Save size={16} />}
                    Create Supplier
                 </button>
              </div>
           </div>
        </div>
      )}

      {/* STATUS SYSTEM */}
      {status && status.message && (
        <div className={`fixed bottom-10 left-1/2 -translate-x-1/2 px-10 py-5 flex items-center gap-6 text-sm font-black uppercase tracking-widest z-50 rounded-[2rem] shadow-2xl border ${status.type === 'success' ? 'bg-emerald-600 text-white border-emerald-400' : 'bg-rose-600 text-white border-rose-400'} animate-in slide-in-from-bottom-10 fade-in transition-all duration-300 ${isFading ? 'opacity-0 translate-y-10 scale-95' : 'opacity-100 scale-100'}`}>
          <div className="flex items-center gap-4">
            {status.type === 'success' ? <CheckCircle size={24} /> : <AlertCircle size={24} />}
            {status.message}
          </div>
        </div>
      )}
    </div>
  );
}

export default App;
